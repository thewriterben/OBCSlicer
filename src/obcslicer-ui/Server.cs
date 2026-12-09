using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ObcSlice;

namespace ObcSlicerUi;

/// <summary>Loopback HTTP server driving the pipeline. Handlers are pure
/// (request JSON in → response JSON out) so they are testable without sockets.
/// Every response carries the underlying record/degradations verbatim — the UI's
/// job is to show them loudly, never to summarize them away.</summary>
public sealed class Server
{
    /// <summary>The request header that carries the per-run token.</summary>
    public const string StrTokenHeader = "X-OBCSlicer-Token";

    private readonly string _strUiHtmlPath;
    private readonly string _strConfigPath;
    private readonly string _strToken;
    private int _nPort;

    /// <summary>strToken is this run's secret. Every route but the page itself
    /// requires it in the X-OBCSlicer-Token header. The page holds no secret and
    /// gets the token from the address fragment the server prints and opens, so
    /// a local program that can only send HTTP to 127.0.0.1 has no way to learn
    /// it (house rule 7; red-team AUT-12, fix review S3).</summary>
    public Server(string strUiHtmlPath, string strConfigPath, string strToken)
    {
        if (string.IsNullOrEmpty(strToken))
            throw new ArgumentException("the GUI server needs a non-empty token", nameof(strToken));
        _strUiHtmlPath = strUiHtmlPath;
        _strConfigPath = strConfigPath;
        _strToken = strToken;
    }

    /// <summary>Serves until the process ends. With bOpenBrowser, opens the
    /// page's address, token included, once the listener is up.</summary>
    public void Run(int nPort, bool bOpenBrowser)
    {
        _nPort = nPort;
        using var oListener = new HttpListener();
        oListener.Prefixes.Add($"http://127.0.0.1:{nPort}/");
        oListener.Start();
        // The token rides in the fragment: a browser never sends a fragment to
        // a server, so it is in no request line, log or Referer.
        string strUrl = $"http://127.0.0.1:{nPort}/#token={_strToken}";
        Console.WriteLine($"obcslicer-ui: {strUrl}");
        Console.WriteLine("  This address holds this run's token; a new run makes a new one. (Ctrl+C to stop)");
        if (bOpenBrowser)
            Process.Start(new ProcessStartInfo(strUrl) { UseShellExecute = true })?.Dispose();
        while (true)
        {
            HttpListenerContext oCtx = oListener.GetContext();
            try
            {
                Handle(oCtx);
            }
            catch (Exception e)
            {
                TryWrite(oCtx, 500, "application/json",
                    JsonSerializer.Serialize(new { error = e.Message }));
            }
        }
    }

    /// <summary>Refuse a request that did not come from this server's own page.
    /// Loopback binding alone is not enough, measured 2026-12-09 against
    /// HttpListener on Windows and Chromium 156: http.sys accepted a foreign
    /// Host header (the DNS-rebinding shape), and a page from another origin
    /// reached the write routes with a no-cors text/plain POST, which a browser
    /// sends without a preflight. Same-origin POSTs from the page do carry an
    /// Origin header, so the page's own origin is allowed and any other is not.
    /// Writes must be application/json, which a foreign page cannot send without
    /// a CORS preflight that this server never answers.
    /// None of that keeps out a program on this PC that sends the right Host and
    /// no Origin, so every route except the page itself also needs the per-run
    /// token, checked before the method, the route or the body is looked at.</summary>
    private static (int, string)? Refusal(
        string strMethod, string strPath, string? strHost, string? strOrigin, string? strContentType,
        string? strGivenToken, string strToken, int nPort)
    {
        string strSelf = $"127.0.0.1:{nPort}";
        if (!string.Equals(strHost, strSelf, StringComparison.OrdinalIgnoreCase))
            return (403, $"Host '{strHost}' is not this server; open http://{strSelf}/.");
        if (strOrigin is not null && !string.Equals(strOrigin, "http://" + strSelf, StringComparison.OrdinalIgnoreCase))
            return (403, $"Origin '{strOrigin}' is not this server's page.");
        if (strMethod == "GET" && strPath == "/")
            return null; // the page holds no secret
        if (strGivenToken is null || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(strGivenToken), Encoding.UTF8.GetBytes(strToken)))
            return (401, $"{strPath}: missing or wrong {StrTokenHeader}; open the address obcslicer-ui printed when it started.");
        if (strMethod == "GET" && strPath == "/api/config")
            return null;
        if (strMethod != "POST")
            return (405, $"{strMethod} {strPath}: only POST is accepted here.");
        string? strMediaType = strContentType?.Split(';')[0].Trim();
        if (!string.Equals(strMediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            return (415, $"{strPath}: Content-Type must be application/json, got '{strContentType}'.");
        return null;
    }

    private void Handle(HttpListenerContext oCtx)
    {
        string strPath = oCtx.Request.Url?.AbsolutePath ?? "/";
        if (Refusal(oCtx.Request.HttpMethod, strPath, oCtx.Request.Headers["Host"],
                oCtx.Request.Headers["Origin"], oCtx.Request.Headers["Content-Type"],
                oCtx.Request.Headers[StrTokenHeader], _strToken, _nPort)
            is (int nRefused, string strWhy))
        {
            TryWrite(oCtx, nRefused, "application/json", JsonSerializer.Serialize(new { error = strWhy }));
            return;
        }
        if (oCtx.Request.HttpMethod == "GET" && strPath == "/")
        {
            TryWrite(oCtx, 200, "text/html; charset=utf-8", File.ReadAllText(_strUiHtmlPath));
            return;
        }
        if (oCtx.Request.HttpMethod == "GET" && strPath == "/api/config")
        {
            TryWrite(oCtx, 200, "application/json",
                File.Exists(_strConfigPath) ? File.ReadAllText(_strConfigPath) : "{}");
            return;
        }

        string strBody;
        using (var oReader = new StreamReader(oCtx.Request.InputStream, Encoding.UTF8))
            strBody = oReader.ReadToEnd();

        (int nStatus, string strJson) = strPath switch
        {
            "/api/config" => SaveConfig(strBody),
            "/api/fieldcompile" => FieldCompile(strBody),
            "/api/compile3mf" => Compile3mf(strBody),
            "/api/slice" => Slice(strBody),
            "/api/stage" => StageOrPropose("stage_for_studio", strBody),
            "/api/propose-upload" => StageOrPropose("propose_upload", strBody),
            "/api/propose-print" => StageOrPropose("propose_print", strBody),
            "/api/studio-state" => StudioState(strBody),
            _ => (404, JsonSerializer.Serialize(new { error = $"no route {strPath}" })),
        };
        TryWrite(oCtx, nStatus, "application/json", strJson);
    }

    // ---- handlers (public static: exercised directly by tests) ----------------

    private (int, string) SaveConfig(string strBody)
    {
        JsonDocument.Parse(strBody); // validate before persisting
        Directory.CreateDirectory(Path.GetDirectoryName(_strConfigPath)!);
        File.WriteAllText(_strConfigPath, strBody);
        return (200, "{\"saved\":true}");
    }

    /// <summary>Field compile via the fieldengine executable (subprocess — it
    /// needs the PicoGK native stack). Body: { spec_path, outdir, spec_text? }.
    /// When spec_text is present it is written to spec_path first (the editor's
    /// save), after validating it parses as JSON. The engine is the operator's
    /// OBCSLICE_FIELDENGINE, else the probe; a body that names one is refused
    /// before anything is written or started.</summary>
    public static (int, string) FieldCompile(string strBody)
    {
        using JsonDocument oDoc = JsonDocument.Parse(strBody);
        try
        {
            ObcSlicerMcp.Tools.RefuseOperatorPinned(oDoc.RootElement);
        }
        catch (ObcSlicerMcp.Tools.ToolError e)
        {
            return (422, JsonSerializer.Serialize(new { error = e.Message }));
        }
        string strSpec = StrReq(oDoc.RootElement, "spec_path");
        string strOutDir = StrReq(oDoc.RootElement, "outdir");
        if (StrOpt(oDoc.RootElement, "spec_text") is string strText && strText.Length > 0)
        {
            try { JsonDocument.Parse(strText); }
            catch (JsonException e)
            {
                return (422, JsonSerializer.Serialize(new { error = "spec is not valid JSON: " + e.Message }));
            }
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(strSpec))!);
            File.WriteAllText(strSpec, strText);
        }
        string strEngine = Environment.GetEnvironmentVariable("OBCSLICE_FIELDENGINE")
            ?? StrProbeFieldEngine();

        var oPsi = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        if (strEngine.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            oPsi.FileName = "dotnet";
            foreach (string s in new[] { "run", "--project", strEngine, "-c", "Release", "--" })
                oPsi.ArgumentList.Add(s);
        }
        else
        {
            oPsi.FileName = strEngine;
        }
        foreach (string s in new[] { "compile", "--spec", strSpec, "--outdir", strOutDir })
            oPsi.ArgumentList.Add(s);

        using Process oP = Process.Start(oPsi)!;
        string strOut = oP.StandardOutput.ReadToEnd();
        string strErr = oP.StandardError.ReadToEnd();
        oP.WaitForExit();

        string strRecordPath = Path.Combine(strOutDir, "field.json");
        return (oP.ExitCode == 0 ? 200 : 422, JsonSerializer.Serialize(new
        {
            exit_code = oP.ExitCode,
            stdout = strOut,
            stderr = strErr,
            record = ORecordOrNull(strRecordPath),
            manifest_path = Path.Combine(strOutDir, "manifest.json"),
        }));
    }

    /// <summary>obc3mf in-process. Body: { manifest_path, allow_open_mesh? }.</summary>
    public static (int, string) Compile3mf(string strBody)
    {
        using JsonDocument oDoc = JsonDocument.Parse(strBody);
        string strManifest = StrReq(oDoc.RootElement, "manifest_path");
        var aArgs = new List<string> { "compile", "--manifest", strManifest };
        if (oDoc.RootElement.TryGetProperty("allow_open_mesh", out JsonElement oA)
            && oA.ValueKind == JsonValueKind.True)
            aArgs.Add("--allow-open-mesh");

        (int nExit, string strConsole) = NCaptured(() => Obc3mf.Program.Main(aArgs.ToArray()));
        string strDir = Path.GetDirectoryName(Path.GetFullPath(strManifest))!;
        string? strOutput = StrManifestOutput(strManifest, strDir);
        return (nExit == 0 ? 200 : 422, JsonSerializer.Serialize(new
        {
            exit_code = nExit,
            console = strConsole,
            threemf_path = strOutput,
            record = strOutput is null ? null : ORecordOrNull(strOutput + ".project.json"),
        }));
    }

    /// <summary>obcslice in-process. Body: { model, machine, process, filaments[],
    /// outdir, design_sidecar?, dry_run? }. The slicer is the operator's
    /// OBCSLICE_ORCA; a body that names one is refused.</summary>
    public static (int, string) Slice(string strBody)
    {
        using JsonDocument oDoc = JsonDocument.Parse(strBody);
        JsonElement o = oDoc.RootElement;
        try
        {
            ObcSlicerMcp.Tools.RefuseOperatorPinned(o);
        }
        catch (ObcSlicerMcp.Tools.ToolError e)
        {
            return (422, JsonSerializer.Serialize(new { error = e.Message }));
        }
        var aFilaments = new List<string>();
        if (o.TryGetProperty("filaments", out JsonElement oF) && oF.ValueKind == JsonValueKind.Array)
            foreach (JsonElement e in oF.EnumerateArray())
                if (e.GetString() is string s && s.Length > 0)
                    aFilaments.Add(s);
        try
        {
            SliceOperation.Outcome oOutcome = SliceOperation.Execute(new SliceOperation.Request
            {
                StrModel = StrReq(o, "model"),
                StrMachine = StrReq(o, "machine"),
                StrProcess = StrReq(o, "process"),
                AstrFilaments = aFilaments,
                StrOutDir = StrReq(o, "outdir"),
                StrSlicer = Environment.GetEnvironmentVariable("OBCSLICE_ORCA"),
                StrDesignSidecar = StrOpt(o, "design_sidecar"),
                BDryRun = o.TryGetProperty("dry_run", out JsonElement oD) && oD.ValueKind == JsonValueKind.True,
            });
            return (oOutcome.NExitCode == 0 ? 200 : 422, JsonSerializer.Serialize(new
            {
                exit_code = oOutcome.NExitCode,
                record_path = oOutcome.StrRecordPath,
                record = ORecordOrNull(oOutcome.StrRecordPath),
                gcode = oOutcome.Outputs.Select(g => new { g.StrName, g.StrSha256, g.NPlate }),
                gcode_stats = OGcodeStats(StrReq(o, "outdir")),
            }));
        }
        catch (Exception e) when (e is InvalidDataException or FileNotFoundException or ArgumentException)
        {
            return (422, JsonSerializer.Serialize(new { error = e.Message }));
        }
    }

    /// <summary>MCP tools reused directly. Body = the tool's arguments object.</summary>
    public static (int, string) StageOrPropose(string strTool, string strBody)
    {
        using JsonDocument oDoc = JsonDocument.Parse(strBody);
        try
        {
            return (200, ObcSlicerMcp.Tools.StrCall(strTool, oDoc.RootElement));
        }
        catch (ObcSlicerMcp.Tools.ToolError e)
        {
            return (422, JsonSerializer.Serialize(new { error = e.Message }));
        }
    }

    private static (int, string) StudioState(string strBody)
    {
        string strBase = "http://127.0.0.1:8770";
        try
        {
            using var oClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            string strState = oClient.GetStringAsync(strBase + "/api/state").GetAwaiter().GetResult();
            string strPending = oClient.GetStringAsync(strBase + "/api/agent/pending").GetAwaiter().GetResult();
            return (200, $"{{\"state\":{strState},\"pending\":{strPending}}}");
        }
        catch (Exception e)
        {
            return (200, JsonSerializer.Serialize(new { unreachable = e.Message }));
        }
    }

    // ---- helpers --------------------------------------------------------------

    private static string StrReq(JsonElement o, string strKey)
        => o.TryGetProperty(strKey, out JsonElement e) && e.GetString() is string s && s.Length > 0
            ? s : throw new InvalidDataException($"missing '{strKey}'");

    private static string? StrOpt(JsonElement o, string strKey)
        => o.TryGetProperty(strKey, out JsonElement e) && e.ValueKind == JsonValueKind.String
            ? e.GetString() : null;

    private static object? ORecordOrNull(string strPath)
        => File.Exists(strPath)
            ? JsonSerializer.Deserialize<object>(File.ReadAllText(strPath)) : null;

    private static string? StrManifestOutput(string strManifest, string strDir)
    {
        try
        {
            using JsonDocument oDoc = JsonDocument.Parse(File.ReadAllText(strManifest));
            string? strOut = oDoc.RootElement.GetProperty("output").GetString();
            return strOut is null ? null
                : Path.IsPathRooted(strOut) ? strOut : Path.Combine(strDir, strOut);
        }
        catch { return null; }
    }

    private static object OGcodeStats(string strOutDir)
    {
        var aStats = new List<object>();
        if (!Directory.Exists(strOutDir))
            return aStats;
        foreach (string strGcode in Directory.EnumerateFiles(strOutDir, "plate_*.gcode"))
        {
            int nT0 = 0, nT1 = 0;
            string strLayers = "?", strFilaments = "?";
            foreach (string strLine in File.ReadLines(strGcode))
            {
                if (strLine.StartsWith("T0")) nT0++;
                else if (strLine.StartsWith("T1")) nT1++;
                else if (strLine.StartsWith("; total layer number:"))
                    strLayers = strLine[21..].Trim();
                else if (strLine.StartsWith("; filament:"))
                    strFilaments = strLine[11..].Trim();
            }
            aStats.Add(new { file = Path.GetFileName(strGcode), layers = strLayers,
                filaments = strFilaments, toolchanges_t0 = nT0, toolchanges_t1 = nT1 });
        }
        return aStats;
    }

    private static (int, string) NCaptured(Func<int> oRun)
    {
        var oOldOut = Console.Out;
        var oOldErr = Console.Error;
        var oSb = new StringWriter();
        try
        {
            Console.SetOut(oSb);
            Console.SetError(oSb);
            int nExit = oRun();
            return (nExit, oSb.ToString());
        }
        finally
        {
            Console.SetOut(oOldOut);
            Console.SetError(oOldErr);
        }
    }

    private static string StrProbeFieldEngine()
    {
        // Repo-relative probes from the running binary's location upward.
        string strBase = AppContext.BaseDirectory;
        for (DirectoryInfo? oDir = new(strBase); oDir is not null; oDir = oDir.Parent)
        {
            string strExe = Path.Combine(oDir.FullName, "src", "fieldengine",
                "bin", "Release", "net9.0", "fieldengine.exe");
            if (File.Exists(strExe))
                return strExe;
            string strProj = Path.Combine(oDir.FullName, "src", "fieldengine", "fieldengine.csproj");
            if (File.Exists(strProj))
                return strProj;
        }
        throw new InvalidDataException(
            "fieldengine not found — set OBCSLICE_FIELDENGINE to its exe or csproj path.");
    }

    private static void TryWrite(HttpListenerContext oCtx, int nStatus, string strContentType, string strBody)
    {
        try
        {
            byte[] ab = Encoding.UTF8.GetBytes(strBody);
            oCtx.Response.StatusCode = nStatus;
            oCtx.Response.ContentType = strContentType;
            oCtx.Response.ContentLength64 = ab.Length;
            oCtx.Response.OutputStream.Write(ab, 0, ab.Length);
            oCtx.Response.Close();
        }
        catch { /* client went away */ }
    }
}
