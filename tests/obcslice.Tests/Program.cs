using System.Text;
using ObcSlice;

namespace ObcSlice.Tests;

/// <summary>Zero-dependency test runner. Each public static parameterless method
/// in Tests is a case; any unhandled exception is a failure. Exit 0 iff all pass.</summary>
public static class Program
{
    public static int Main()
    {
        int nFailed = 0, nPassed = 0;
        foreach (var oMethod in typeof(Tests).GetMethods(
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
        {
            if (oMethod.GetParameters().Length != 0 || oMethod.ReturnType != typeof(void))
                continue;
            try
            {
                oMethod.Invoke(null, null);
                nPassed++;
                Console.WriteLine($"PASS {oMethod.Name}");
            }
            catch (Exception e)
            {
                nFailed++;
                Console.WriteLine($"FAIL {oMethod.Name}: {e.InnerException?.Message ?? e.Message}");
            }
        }
        Console.WriteLine($"{nPassed} passed, {nFailed} failed");
        return nFailed == 0 ? 0 : 1;
    }
}

public static class Assert
{
    public static void Equal(string strExpected, string strActual)
    {
        if (strExpected != strActual)
            throw new Exception($"expected:\n{strExpected}\nactual:\n{strActual}");
    }

    public static void True(bool bCondition, string strWhat)
    {
        if (!bCondition)
            throw new Exception($"expected true: {strWhat}");
    }

    public static void Throws<T>(Action oAction, string strWhat) where T : Exception
    {
        try { oAction(); }
        catch (T) { return; }
        catch (Exception e) { throw new Exception($"{strWhat}: threw {e.GetType().Name}, wanted {typeof(T).Name}"); }
        throw new Exception($"{strWhat}: did not throw {typeof(T).Name}");
    }
}

public static partial class Tests
{
    // ---- CanonicalJson: byte compatibility with python json.dumps(sort_keys=True,
    // separators=(",",":")) — the BINGO/ODC contract ---------------------------

    public static void CanonicalSortsKeysAndEscapesNonAscii()
    {
        var oObj = new Dictionary<string, object?> { ["b"] = 1, ["a"] = "\u00e9" };
        Assert.Equal("{\"a\":\"\\u00e9\",\"b\":1}", Encoding.ASCII.GetString(CanonicalJson.Serialize(oObj)));
    }

    public static void CanonicalNestedAndScalars()
    {
        var oObj = new Dictionary<string, object?>
        {
            ["z"] = new List<object?> { null, true, false, 42L, "x\n" },
            ["a"] = new Dictionary<string, object?> { ["k"] = "v" },
        };
        Assert.Equal("{\"a\":{\"k\":\"v\"},\"z\":[null,true,false,42,\"x\\n\"]}",
            Encoding.ASCII.GetString(CanonicalJson.Serialize(oObj)));
    }

    public static void CanonicalControlCharsEscaped()
    {
        Assert.Equal("\"\\u0001\\t\\\"\\\\\"",
            Encoding.ASCII.GetString(CanonicalJson.Serialize("\u0001\t\"\\")));
    }

    public static void CanonicalRejectsFloats()
    {
        Assert.Throws<ArgumentException>(() => CanonicalJson.Serialize(1.5), "float");
        Assert.Throws<ArgumentException>(
            () => CanonicalJson.Serialize(new Dictionary<string, object?> { ["a"] = 0.1f }), "nested float");
    }

    // ---- SliceRecord ---------------------------------------------------------

    private static SliceRecord ORecord(IReadOnlyList<SliceRecord.OutputRef>? aOutputs = null) => new()
    {
        StrCreatedUtc = "2026-08-23T00:00:00Z",
        StrModelName = "m.stl",
        StrModelSha256 = new string('a', 64),
        StrModelMediaType = "model/stl",
        Profiles = new[]
        {
            new SliceRecord.ProfileRef("machine", "mach.json", new string('b', 64), null),
            new SliceRecord.ProfileRef("filament", "f.json", new string('c', 64), 1),
        },
        Overrides = new Dictionary<string, string> { ["curr-bed-type"] = "Textured PEI Plate" },
        Design = new SliceRecord.DesignProvenance(
            "odc/provenance/0.1", new string('d', 64), new string('a', 64), "7"),
        StrSlicerName = "OrcaSlicer_AS",
        StrSlicerBinarySha256 = new string('e', 64),
        StrSlicerCommit = "542cd18d19",
        Invocation = new[] { "orca-slicer", "m.stl" },
        NExitCode = 0,
        Outputs = aOutputs ?? new[] { new SliceRecord.OutputRef("plate_1.gcode", new string('f', 64), 1) },
        StrStderrTail = "",
        Degradations = Array.Empty<Degradation>(),
    };

    public static void RecordBytesAreDeterministic()
    {
        Assert.Equal(
            Encoding.ASCII.GetString(ORecord().ToCanonicalBytes()),
            Encoding.ASCII.GetString(ORecord().ToCanonicalBytes()));
    }

    public static void RecordShapeIsStable()
    {
        string strJson = Encoding.ASCII.GetString(ORecord().ToCanonicalBytes());
        // Spot-check the canonical envelope: sorted top-level keys, schema tag, no whitespace.
        Assert.True(strJson.StartsWith("{\"created_utc\":\"2026-08-23T00:00:00Z\",\"degradations\":[],\"determinism\":\"attested\",\"inputs\":", StringComparison.Ordinal),
            "top-level key order/envelope");
        Assert.True(strJson.Contains("\"record\":\"obc-slice/0.1\""), "schema tag");
        Assert.True(strJson.Contains("\"slot\":1"), "filament slot");
        Assert.True(!strJson.Contains(' ') || strJson.Contains("Textured PEI Plate"),
            "no structural whitespace");
    }

    public static void SidecarVerificationRefusesMismatch()
    {
        string strDir = Directory.CreateTempSubdirectory("obcslice-test").FullName;
        string strSidecar = Path.Combine(strDir, "x.provenance.json");
        File.WriteAllText(strSidecar,
            "{\"schema\":\"odc/provenance/0.1\",\"artifact\":{\"sha256\":\"" + new string('1', 64) + "\"}}");
        Assert.Throws<InvalidDataException>(
            () => SliceRecord.ParseAndVerifySidecar(strSidecar, new string('2', 64), "unknown"),
            "hash mismatch must refuse");
        // Matching hash passes and carries the schema through.
        var oDesign = SliceRecord.ParseAndVerifySidecar(strSidecar, new string('1', 64), "9");
        Assert.Equal("odc/provenance/0.1", oDesign.StrSchema);
        Assert.Equal("9", oDesign.StrRunId);
    }

    public static void SidecarWithoutArtifactHashRefused()
    {
        string strDir = Directory.CreateTempSubdirectory("obcslice-test").FullName;
        string strSidecar = Path.Combine(strDir, "bad.json");
        File.WriteAllText(strSidecar, "{\"schema\":\"odc/provenance/0.1\"}");
        Assert.Throws<InvalidDataException>(
            () => SliceRecord.ParseAndVerifySidecar(strSidecar, new string('1', 64), "unknown"),
            "sidecar without artifact.sha256");
    }

    // ---- OrcaInvocation ------------------------------------------------------

    public static void BuildArgsGolden()
    {
        List<string> astr = OrcaInvocation.BuildArgs(
            "C:\\m.stl", "mach.json", "proc.json", new[] { "f1.json", "f2.json" },
            "out", 0, new Dictionary<string, string> { ["debug"] = "2", ["curr-bed-type"] = "X" });
        Assert.Equal(
            "C:\\m.stl|--load-settings|mach.json;proc.json|--load-filaments|f1.json;f2.json|--slice|0|--outputdir|out|--curr-bed-type|X|--debug|2",
            string.Join('|', astr));
    }

    public static void InheritsDetection()
    {
        string strDir = Directory.CreateTempSubdirectory("obcslice-test").FullName;
        string strFlat = Path.Combine(strDir, "flat.json");
        string strUnflat = Path.Combine(strDir, "unflat.json");
        File.WriteAllText(strFlat, "{\"layer_height\":\"0.2\"}");
        File.WriteAllText(strUnflat, "{\"inherits\":\"fdm_process_common\"}");
        Assert.True(!OrcaInvocation.BProfileHasInherits(strFlat), "flat profile clean");
        Assert.True(OrcaInvocation.BProfileHasInherits(strUnflat), "inherits detected");
    }

    // ---- End to end (dry run) ------------------------------------------------

    public static void DryRunWritesRecordWithDegradations()
    {
        string strDir = Directory.CreateTempSubdirectory("obcslice-e2e").FullName;
        string strModel = Path.Combine(strDir, "part.stl");
        File.WriteAllBytes(strModel, new byte[] { 0x73, 0x74, 0x6c });
        string strMach = Path.Combine(strDir, "mach.json");
        string strProc = Path.Combine(strDir, "proc.json");
        File.WriteAllText(strMach, "{}");
        File.WriteAllText(strProc, "{\"inherits\":\"x\"}");
        string strOut = Path.Combine(strDir, "out");

        int nExit = ObcSlice.Program.Main(new[]
        {
            "slice", "--model", strModel, "--machine", strMach, "--process", strProc,
            "--outdir", strOut, "--dry-run",
        });
        Assert.True(nExit == 0, $"dry run exit 0, got {nExit}");
        string strRecord = File.ReadAllText(Path.Combine(strOut, "part.slice.json"));
        Assert.True(strRecord.Contains("\"no_design_provenance\""), "missing-sidecar degradation");
        Assert.True(strRecord.Contains("\"unflattened_profile\""), "inherits degradation");
        Assert.True(strRecord.Contains("\"dry_run\""), "dry-run degradation");
        Assert.True(strRecord.Contains("\"design_provenance\":null"), "design null");
    }

    // ---- obc3mf --------------------------------------------------------------

    /// <summary>Closed tetrahedron as a binary STL: 4 vertices, 4 faces.</summary>
    private static void WriteTetraStl(string strPath)
    {
        var aoV = new (float, float, float)[] { (0, 0, 0), (1, 0, 0), (0, 1, 0), (0, 0, 1) };
        var aoF = new (int, int, int)[] { (0, 2, 1), (0, 1, 3), (1, 2, 3), (0, 3, 2) };
        using var oW = new BinaryWriter(File.Create(strPath));
        oW.Write(new byte[80]);
        oW.Write((uint)aoF.Length);
        foreach ((int a, int b, int c) in aoF)
        {
            oW.Write(0f); oW.Write(0f); oW.Write(0f); // normal (recomputed by consumers)
            foreach (int n in new[] { a, b, c })
            {
                (float x, float y, float z) = aoV[n];
                oW.Write(x); oW.Write(y); oW.Write(z);
            }
            oW.Write((ushort)0);
        }
    }

    public static void StlTetraReadsClosedAndWelded()
    {
        string strDir = Directory.CreateTempSubdirectory("obc3mf-stl").FullName;
        string strStl = Path.Combine(strDir, "tetra.stl");
        WriteTetraStl(strStl);
        Obc3mf.IndexedMesh oMesh = Obc3mf.StlReader.Read(strStl);
        Assert.True(oMesh.Vertices.Count == 4, $"welded to 4 vertices, got {oMesh.Vertices.Count}");
        Assert.True(oMesh.Triangles.Count == 4, "4 triangles");
        Assert.True(oMesh.NOpenEdges() == 0, "tetrahedron is closed");
    }

    public static void StlAsciiSingleTriangleIsOpen()
    {
        string strDir = Directory.CreateTempSubdirectory("obc3mf-stl").FullName;
        string strStl = Path.Combine(strDir, "tri.stl");
        File.WriteAllText(strStl, """
            solid tri
              facet normal 0 0 1
                outer loop
                  vertex 0 0 0
                  vertex 1 0 0
                  vertex 0 1 0
                endloop
              endfacet
            endsolid tri
            """);
        Obc3mf.IndexedMesh oMesh = Obc3mf.StlReader.Read(strStl);
        Assert.True(oMesh.Triangles.Count == 1, "one triangle parsed");
        Assert.True(oMesh.NOpenEdges() == 3, "single triangle has 3 open edges");
    }

    public static void CompileTwoPartProjectAndVerifyArchive()
    {
        string strDir = Directory.CreateTempSubdirectory("obc3mf-e2e").FullName;
        WriteTetraStl(Path.Combine(strDir, "body.stl"));
        WriteTetraStl(Path.Combine(strDir, "grip.stl"));
        string strManifest = Path.Combine(strDir, "m.json");
        File.WriteAllText(strManifest, """
            { "output": "part.3mf",
              "printer": { "nozzle_diameter_mm": "0.4", "printable_width_mm": 350,
                           "printable_depth_mm": 350, "printable_height_mm": 350 },
              "parts": [
              { "mesh": "body.stl", "name": "body", "filament": 1 },
              { "mesh": "grip.stl", "name": "grip", "filament": 2,
                "overrides": { "nozzle_temperature": "230" } } ] }
            """);
        int nExit = Obc3mf.Program.Main(new[] { "compile", "--manifest", strManifest });
        Assert.True(nExit == 0, $"compile exit 0, got {nExit}");

        string str3mf = Path.Combine(strDir, "part.3mf");
        using var oZip = System.IO.Compression.ZipFile.OpenRead(str3mf);
        foreach (string strEntry in new[] { "[Content_Types].xml", "_rels/.rels",
            "3D/3dmodel.model", "3D/_rels/3dmodel.model.rels",
            "3D/Objects/body_1.model", "3D/Objects/grip_3.model",
            "Metadata/model_settings.config", "Metadata/project_settings.config" })
            Assert.True(oZip.GetEntry(strEntry) is not null, $"archive contains {strEntry}");

        var oNsTable = new System.Xml.NameTable();
        var oNs = new System.Xml.XmlNamespaceManager(oNsTable);
        oNs.AddNamespace("m", "http://schemas.microsoft.com/3dmanufacturing/core/2015/02");
        oNs.AddNamespace("p", "http://schemas.microsoft.com/3dmanufacturing/production/2015/06");

        var oModel = new System.Xml.XmlDocument(oNsTable);
        using (Stream oS = oZip.GetEntry("3D/3dmodel.model")!.Open())
            oModel.Load(oS);
        Assert.Equal("millimeter", oModel.SelectSingleNode("/m:model/@unit", oNs)!.Value!);
        Assert.Equal("p", oModel.SelectSingleNode("/m:model/@requiredextensions", oNs)!.Value!);
        Assert.True(oModel.SelectSingleNode(
            "/m:model/m:metadata[@name='Application']", oNs)!.InnerText.StartsWith("BambuStudio-"),
            "Application tag present (project identity gate)");
        // Root model holds component wrappers (even ids) referencing object files, no inline meshes.
        Assert.True(oModel.SelectNodes("//m:object[m:components]", oNs)!.Count == 2, "two wrapper objects");
        Assert.True(oModel.SelectNodes("//m:mesh", oNs)!.Count == 0, "no inline meshes in root");
        Assert.Equal("/3D/Objects/grip_3.model", oModel.SelectSingleNode(
            "//m:object[@id='4']//m:component/@p:path", oNs)!.Value!);
        Assert.True(oModel.SelectNodes("//m:item", oNs)!.Count == 2, "two build items");

        var oObj = new System.Xml.XmlDocument(oNsTable);
        using (Stream oS = oZip.GetEntry("3D/Objects/body_1.model")!.Open())
            oObj.Load(oS);
        Assert.True(oObj.SelectNodes("//m:object[@id='1']//m:triangle", oNs)!.Count == 4,
            "mesh object 1 has 4 triangles");

        var oConfig = new System.Xml.XmlDocument();
        using (Stream oS = oZip.GetEntry("Metadata/model_settings.config")!.Open())
            oConfig.Load(oS);
        // model_settings objects use the WRAPPER ids (2, 4).
        Assert.Equal("1", oConfig.SelectSingleNode(
            "/config/object[@id='2']/metadata[@key='extruder']/@value")!.Value!);
        Assert.Equal("2", oConfig.SelectSingleNode(
            "/config/object[@id='4']/metadata[@key='extruder']/@value")!.Value!);
        Assert.Equal("230", oConfig.SelectSingleNode(
            "/config/object[@id='4']/metadata[@key='nozzle_temperature']/@value")!.Value!);
        Assert.Equal("1 1", oConfig.SelectSingleNode(
            "/config/plate/metadata[@key='filament_maps']/@value")!.Value!);
        Assert.True(oConfig.SelectNodes("/config/plate/model_instance")!.Count == 2, "plate instances");
        Assert.True(oConfig.SelectNodes("/config/assemble/assemble_item")!.Count == 2, "assemble items");

        using (Stream oS = oZip.GetEntry("Metadata/project_settings.config")!.Open())
        using (var oPs = System.Text.Json.JsonDocument.Parse(oS))
        {
            Assert.True(oPs.RootElement.GetProperty("filament_colour").GetArrayLength() == 2,
                "filament arrays sized to slot count");
            Assert.Equal("350", oPs.RootElement.GetProperty("printable_height").GetString()!);
            Assert.Equal("0.4", oPs.RootElement.GetProperty("nozzle_diameter")[0].GetString()!);
        }

        string strRecord = File.ReadAllText(str3mf + ".project.json");
        Assert.True(strRecord.Contains("\"record\":\"obc-project/0.2\""), "compile record schema");
        Assert.True(strRecord.Contains("\"structure\":\"orca-project\""), "structure recorded");
        Assert.True(strRecord.Contains(SliceRecord.StrHashFile(str3mf)), "record attests 3mf hash");
        Assert.True(strRecord.Contains("\"degradations\":[]"), "clean compile has empty degradations");
    }

    public static void CompileAssemblyModeStructure()
    {
        string strDir = Directory.CreateTempSubdirectory("obc3mf-asm").FullName;
        WriteTetraStl(Path.Combine(strDir, "lower.stl"));
        WriteTetraStl(Path.Combine(strDir, "upper.stl"));
        string strManifest = Path.Combine(strDir, "m.json");
        File.WriteAllText(strManifest, """
            { "output": "asm.3mf", "assembly": true,
              "printer": { "nozzle_diameter_mm": "0.4", "printable_width_mm": 350,
                           "printable_depth_mm": 350, "printable_height_mm": 350 },
              "parts": [
              { "mesh": "lower.stl", "name": "lower", "filament": 1,
                "overrides": { "sparse_infill_density": "80%" } },
              { "mesh": "upper.stl", "name": "upper", "filament": 2 } ] }
            """);
        Assert.True(Obc3mf.Program.Main(new[] { "compile", "--manifest", strManifest }) == 0,
            "assembly compile ok");

        using var oZip = System.IO.Compression.ZipFile.OpenRead(Path.Combine(strDir, "asm.3mf"));
        var oNsTable = new System.Xml.NameTable();
        var oNs = new System.Xml.XmlNamespaceManager(oNsTable);
        oNs.AddNamespace("m", "http://schemas.microsoft.com/3dmanufacturing/core/2015/02");
        var oModel = new System.Xml.XmlDocument(oNsTable);
        using (Stream oS = oZip.GetEntry("3D/3dmodel.model")!.Open())
            oModel.Load(oS);
        Assert.True(oModel.SelectNodes("//m:object[m:components]", oNs)!.Count == 1,
            "one wrapper object in assembly mode");
        Assert.True(oModel.SelectNodes("//m:component", oNs)!.Count == 2,
            "wrapper holds both meshes as components");
        Assert.True(oModel.SelectNodes("//m:item", oNs)!.Count == 1, "one build item");
        // Placement: tetra bbox is (0..1)^3, plate 350x350 → center translation 174.5, floor Z 0.
        Assert.Equal("1 0 0 0 1 0 0 0 1 174.5 174.5 0",
            oModel.SelectSingleNode("//m:item/@transform", oNs)!.Value!);

        var oConfig = new System.Xml.XmlDocument();
        using (Stream oS = oZip.GetEntry("Metadata/model_settings.config")!.Open())
            oConfig.Load(oS);
        Assert.True(oConfig.SelectNodes("/config/object")!.Count == 1, "one config object");
        Assert.Equal("1", oConfig.SelectSingleNode(
            "/config/object/part[@id='1']/metadata[@key='extruder']/@value")!.Value!);
        Assert.Equal("2", oConfig.SelectSingleNode(
            "/config/object/part[@id='3']/metadata[@key='extruder']/@value")!.Value!);
        // Per-part process overrides ride the same metadata seam (P3 grading).
        Assert.Equal("80%", oConfig.SelectSingleNode(
            "/config/object/part[@id='1']/metadata[@key='sparse_infill_density']/@value")!.Value!);
        Assert.True(oConfig.SelectNodes("/config/plate/model_instance")!.Count == 1,
            "single plate instance");
        string strRecord = File.ReadAllText(Path.Combine(strDir, "asm.3mf.project.json"));
        Assert.True(strRecord.Contains("\"structure\":\"orca-project-assembly\""),
            "assembly structure recorded");
    }

    public static void CompileRefusesOpenMeshWithoutFlag()
    {
        string strDir = Directory.CreateTempSubdirectory("obc3mf-open").FullName;
        File.WriteAllText(Path.Combine(strDir, "tri.stl"), """
            solid t
              facet normal 0 0 1
                outer loop
                  vertex 0 0 0
                  vertex 1 0 0
                  vertex 0 1 0
                endloop
              endfacet
            endsolid t
            """);
        string strManifest = Path.Combine(strDir, "m.json");
        File.WriteAllText(strManifest,
            "{ \"output\": \"t.3mf\", \"printer\": { \"nozzle_diameter_mm\": \"0.4\", " +
            "\"printable_width_mm\": 350, \"printable_depth_mm\": 350, \"printable_height_mm\": 350 }, " +
            "\"parts\": [ { \"mesh\": \"tri.stl\", \"filament\": 1 } ] }");
        Assert.True(Obc3mf.Program.Main(new[] { "compile", "--manifest", strManifest }) == 2,
            "open mesh refused");
        Assert.True(Obc3mf.Program.Main(
            new[] { "compile", "--manifest", strManifest, "--allow-open-mesh" }) == 0,
            "allowed with flag");
        Assert.True(File.ReadAllText(Path.Combine(strDir, "t.3mf.project.json"))
            .Contains("\"open_mesh\""), "degradation recorded");
    }

    public static void CompileRefusesExtruderOverride()
    {
        string strDir = Directory.CreateTempSubdirectory("obc3mf-ov").FullName;
        WriteTetraStl(Path.Combine(strDir, "a.stl"));
        string strManifest = Path.Combine(strDir, "m.json");
        File.WriteAllText(strManifest,
            "{ \"output\": \"a.3mf\", \"printer\": { \"nozzle_diameter_mm\": \"0.4\", " +
            "\"printable_width_mm\": 350, \"printable_depth_mm\": 350, \"printable_height_mm\": 350 }, " +
            "\"parts\": [ { \"mesh\": \"a.stl\", \"filament\": 1, " +
            "\"overrides\": { \"extruder\": \"2\" } } ] }");
        Assert.True(Obc3mf.Program.Main(new[] { "compile", "--manifest", strManifest }) == 2,
            "extruder override must be refused");
    }

    public static void CompileRefusesMissingPrinterBlock()
    {
        string strDir = Directory.CreateTempSubdirectory("obc3mf-nopr").FullName;
        WriteTetraStl(Path.Combine(strDir, "a.stl"));
        string strManifest = Path.Combine(strDir, "m.json");
        File.WriteAllText(strManifest,
            "{ \"output\": \"a.3mf\", \"parts\": [ { \"mesh\": \"a.stl\", \"filament\": 1 } ] }");
        Assert.True(Obc3mf.Program.Main(new[] { "compile", "--manifest", strManifest }) == 2,
            "missing printer block must be refused — machine facts are never defaulted");
    }

    // ---- MCP server ----------------------------------------------------------

    private static System.Text.Json.JsonElement OMcp(string strRequest)
    {
        string? strResponse = ObcSlicerMcp.McpServer.StrHandleMessage(strRequest);
        Assert.True(strResponse is not null, "expected a response");
        return System.Text.Json.JsonDocument.Parse(strResponse!).RootElement;
    }

    public static void McpInitializeHandshake()
    {
        var o = OMcp("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\"," +
            "\"params\":{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{}}}");
        Assert.Equal("2025-03-26", o.GetProperty("result").GetProperty("protocolVersion").GetString()!);
        Assert.Equal("obcslicer-mcp",
            o.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString()!);
    }

    public static void McpNotificationsAreSilent()
    {
        Assert.True(ObcSlicerMcp.McpServer.StrHandleMessage(
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}") is null,
            "notification must produce no response");
    }

    public static void McpToolsListAndUnknownMethod()
    {
        var o = OMcp("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}");
        string strJson = o.GetRawText();
        Assert.True(strJson.Contains("\"slice\"") && strJson.Contains("\"stage_for_studio\""),
            "both tools listed");
        var oErr = OMcp("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"resources/list\"}");
        Assert.True(oErr.GetProperty("error").GetProperty("code").GetInt32() == -32601,
            "unknown method → -32601");
    }

    public static void McpSliceDryRunAndStageRefusal()
    {
        string strDir = Directory.CreateTempSubdirectory("obcslice-mcp").FullName;
        string strModel = Path.Combine(strDir, "part.stl");
        File.WriteAllBytes(strModel, new byte[] { 9, 9, 9 });
        File.WriteAllText(Path.Combine(strDir, "mach.json"), "{}");
        File.WriteAllText(Path.Combine(strDir, "proc.json"), "{}");
        string strOut = Path.Combine(strDir, "out");

        string strArgs = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["model"] = strModel,
            ["machine"] = Path.Combine(strDir, "mach.json"),
            ["process"] = Path.Combine(strDir, "proc.json"),
            ["outdir"] = strOut,
            ["dry_run"] = true,
        });
        var o = OMcp("{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\"," +
            $"\"params\":{{\"name\":\"slice\",\"arguments\":{strArgs}}}}}");
        Assert.True(!o.GetProperty("result").GetProperty("isError").GetBoolean(), "slice dry run ok");
        string strRecordPath = Path.Combine(strOut, "part.slice.json");
        Assert.True(File.Exists(strRecordPath), "record written via MCP");

        // Staging must refuse a dry-run record.
        File.WriteAllText(Path.Combine(strDir, "fake.gcode"), "G28\n");
        string strStageArgs = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["gcode"] = Path.Combine(strDir, "fake.gcode"),
            ["slice_record"] = strRecordPath,
            ["staging_dir"] = Path.Combine(strDir, "staging"),
        });
        var oStage = OMcp("{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools/call\"," +
            $"\"params\":{{\"name\":\"stage_for_studio\",\"arguments\":{strStageArgs}}}}}");
        Assert.True(oStage.GetProperty("result").GetProperty("isError").GetBoolean(),
            "stage must refuse dry_run record");
        Assert.True(oStage.GetRawText().Contains("dry_run"), "refusal names the degradation");
    }

    public static void McpStageHappyPathAndUnattestedRefusal()
    {
        string strDir = Directory.CreateTempSubdirectory("obcslice-stage").FullName;
        string strGcode = Path.Combine(strDir, "plate_1.gcode");
        File.WriteAllText(strGcode, "G28\nG1 X10\n");
        string strGcodeSha = SliceRecord.StrHashFile(strGcode);

        SliceRecord oRecord = ORecord(new[] { new SliceRecord.OutputRef("plate_1.gcode", strGcodeSha, 1) });
        string strRecordPath = Path.Combine(strDir, "part.slice.json");
        File.WriteAllBytes(strRecordPath, oRecord.ToCanonicalBytes());

        string strStaging = Path.Combine(strDir, "staging");
        string strArgs = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["gcode"] = strGcode, ["slice_record"] = strRecordPath, ["staging_dir"] = strStaging,
        });
        var o = OMcp("{\"jsonrpc\":\"2.0\",\"id\":6,\"method\":\"tools/call\"," +
            $"\"params\":{{\"name\":\"stage_for_studio\",\"arguments\":{strArgs}}}}}");
        Assert.True(!o.GetProperty("result").GetProperty("isError").GetBoolean(), "stage ok");
        // Name leads with the design hash's first 12 (ORecord's design = 'a'*64) so
        // AdvancedStudio's carries_design_hash check passes, then the gcode hash.
        string strExpectedName = $"{new string('a', 12)}-{strGcodeSha[..12]}.gcode";
        Assert.True(File.Exists(Path.Combine(strStaging, strExpectedName)),
            $"design+gcode-hash-named gcode staged ({strExpectedName})");
        // Both files are placed under temporary names first; none may be left behind.
        Assert.True(Directory.GetFiles(strStaging).Length == 2,
            "the staging folder holds the G-code and its record, and nothing else");

        // Tampered G-code (hash no longer attested) must be refused.
        File.AppendAllText(strGcode, "M104 S999\n");
        var oBad = OMcp("{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"tools/call\"," +
            $"\"params\":{{\"name\":\"stage_for_studio\",\"arguments\":{strArgs}}}}}");
        Assert.True(oBad.GetProperty("result").GetProperty("isError").GetBoolean(),
            "tampered gcode refused");
        // Note: System.Text.Json escapes apostrophes in output, so match a clean substring.
        Assert.True(oBad.GetRawText().Contains("attested outputs"),
            "refusal explains attestation failure");
    }

    // ---- MCP server: a tool throws something that is not a ToolError ---------
    // A refusal is a ToolError and always got an isError reply. Anything else a tool
    // threw used to leave RunLoop and end the process, so that call and every later
    // one went unanswered. These cases spoil a staging request in ways the tool does
    // not check for; what the caller sees is whatever its first unchecked read throws.

    /// <summary>Runs oAction with stderr captured and returns what was written to it. The
    /// server writes to stderr on a background thread (DiagnosticLog), so this waits for
    /// that thread to finish the lines the action posted before it reads the capture.</summary>
    private static string StrCaptureStderr(Action oAction)
    {
        TextWriter oOriginal = Console.Error;
        var oCapture = new StringWriter();
        Console.SetError(oCapture);
        try { oAction(); }
        finally
        {
            ObcSlicerMcp.DiagnosticLog.BWaitIdle(TimeSpan.FromSeconds(10));
            Console.SetError(oOriginal);
        }
        return oCapture.ToString();
    }

    private sealed class StageFixture
    {
        public string StrDir = "";
        public string StrGcode = "";
        public string StrRecord = "";
        public string StrStaging = "";   // not created: the tool makes it
    }

    /// <summary>A G-code file and a valid slice record that attests it, in a fresh folder.</summary>
    private static StageFixture OStageFixture()
    {
        string strDir = Directory.CreateTempSubdirectory("obcslice-fault").FullName;
        var oFix = new StageFixture
        {
            StrDir = strDir,
            StrGcode = Path.Combine(strDir, "plate_1.gcode"),
            StrRecord = Path.Combine(strDir, "part.slice.json"),
            StrStaging = Path.Combine(strDir, "callers-own-staging-folder"),
        };
        File.WriteAllText(oFix.StrGcode, "G28\n");
        File.WriteAllBytes(oFix.StrRecord, ORecord(new[]
        {
            new SliceRecord.OutputRef("plate_1.gcode", SliceRecord.StrHashFile(oFix.StrGcode), 1),
        }).ToCanonicalBytes());
        return oFix;
    }

    /// <summary>Rewrites the fixture's record file after oEdit has changed its JSON.</summary>
    private static void EditRecord(StageFixture oFix, Action<System.Text.Json.Nodes.JsonObject> oEdit)
    {
        var oNode = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(oFix.StrRecord))!.AsObject();
        oEdit(oNode);
        File.WriteAllText(oFix.StrRecord, oNode.ToJsonString());
    }

    private static string StrStageCall(long nId, StageFixture oFix)
        => System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = nId,
            ["method"] = "tools/call",
            ["params"] = new Dictionary<string, object?>
            {
                ["name"] = "stage_for_studio",
                ["arguments"] = new Dictionary<string, object?>
                {
                    ["gcode"] = oFix.StrGcode,
                    ["slice_record"] = oFix.StrRecord,
                    ["staging_dir"] = oFix.StrStaging,
                },
            },
        });

    public static void McpToolFaultIsAnsweredWithIsError()
    {
        // Control: unspoiled, the fixture stages. Each failure below is the spoiling's doing.
        Assert.True(!OMcp(StrStageCall(1, OStageFixture()))
            .GetProperty("result").GetProperty("isError").GetBoolean(), "an unspoiled record stages");

        var aFaults = new (string strWhat, string strType, Action<StageFixture> oSpoil)[]
        {
            ("record without degradations", "KeyNotFoundException",
                oFix => EditRecord(oFix, oRec => oRec.Remove("degradations"))),
            ("degradations is a number", "InvalidOperationException",
                oFix => EditRecord(oFix, oRec => oRec["degradations"] = 3)),
            ("result without outputs", "KeyNotFoundException",
                oFix => EditRecord(oFix, oRec => oRec["result"]!.AsObject().Remove("outputs"))),
            ("record file cut off mid-way", "JsonReaderException",
                oFix => File.WriteAllText(oFix.StrRecord, "{\"record\":\"obc-sl")),
            ("staging_dir is an existing file", "IOException",
                oFix => File.WriteAllText(oFix.StrStaging, "not a folder")),
        };

        foreach (var (strWhat, strType, oSpoil) in aFaults)
        {
            StageFixture oFix = OStageFixture();
            oSpoil(oFix);
            System.Text.Json.JsonElement oReply = default;
            string strStderr = StrCaptureStderr(() => oReply = OMcp(StrStageCall(7, oFix)));

            Assert.True(oReply.GetProperty("id").GetInt64() == 7, $"{strWhat}: the reply carries the call's id");
            System.Text.Json.JsonElement oResult = oReply.GetProperty("result");
            Assert.True(oResult.GetProperty("isError").GetBoolean(), $"{strWhat}: isError is true");
            System.Text.Json.JsonElement oContent = oResult.GetProperty("content")[0];
            Assert.True(oContent.GetProperty("type").GetString() == "text", $"{strWhat}: text content, as a refusal has");
            string strText = oContent.GetProperty("text").GetString()!;
            Assert.True(strText.Contains($"unexpected {strType}"), $"{strWhat}: the text names the type ({strText})");
            Assert.True(strText.Contains("did not complete"), $"{strWhat}: the text says the call did not complete");
            // The reply promises details on stderr; hold it to that.
            Assert.True(strStderr.Contains("stage_for_studio") && strStderr.Contains(strType),
                $"{strWhat}: the tool and the exception are on stderr ({strStderr})");
        }
    }

    public static void McpToolFaultReplyDoesNotRepeatWhatTheCallerSent()
    {
        // The IOException's own message holds the folder the caller named. The reply must
        // not. (S23 is open: refusals still repeat values. The new path stays clean.)
        StageFixture oFix = OStageFixture();
        File.WriteAllText(oFix.StrStaging, "not a folder");
        System.Text.Json.JsonElement oReply = default;
        string strStderr = StrCaptureStderr(() => oReply = OMcp(StrStageCall(1, oFix)));

        // Leaf names are plain letters, so JSON escaping cannot hide them in the reply.
        string strStagingLeaf = Path.GetFileName(oFix.StrStaging);
        string strDirLeaf = Path.GetFileName(oFix.StrDir);
        Assert.True(strStderr.Contains(strStagingLeaf) && strStderr.Contains(strDirLeaf),
            "precondition: the exception's message repeats the paths, so the check below can fail");
        string strRaw = oReply.GetRawText();
        Assert.True(!strRaw.Contains(strStagingLeaf), "the reply does not repeat the staging folder");
        Assert.True(!strRaw.Contains(strDirLeaf), "the reply does not repeat the caller's folder");
    }

    public static void McpRunLoopAnswersTheNextRequestAfterAToolFault()
    {
        StageFixture oFix = OStageFixture();
        EditRecord(oFix, oRec => oRec.Remove("degradations"));
        string strInput = StrStageCall(1, oFix) + "\n"
            + "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}\n";
        var oOut = new StringWriter();
        StrCaptureStderr(() => ObcSlicerMcp.McpServer.RunLoop(new StringReader(strInput), oOut));

        string[] aReplies = oOut.ToString().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        Assert.True(aReplies.Length == 2, $"two requests, two replies (got {aReplies.Length})");
        System.Text.Json.JsonElement oFirst = System.Text.Json.JsonDocument.Parse(aReplies[0]).RootElement;
        System.Text.Json.JsonElement oSecond = System.Text.Json.JsonDocument.Parse(aReplies[1]).RootElement;
        Assert.True(oFirst.GetProperty("id").GetInt64() == 1
            && oFirst.GetProperty("result").GetProperty("isError").GetBoolean(),
            "the failed call is answered with isError");
        Assert.True(oSecond.GetProperty("id").GetInt64() == 2
            && oSecond.GetRawText().Contains("\"stage_for_studio\""),
            "the next request, tools/list, is answered too");
    }

    // ---- MCP server: messages of the wrong shape ------------------------------
    // Each of these used to throw from StrHandleMessage outside any try: the server
    // exited (0xE0434352) without a reply, and every later request went unanswered
    // (S21). An envelope fault is -32600 and a params fault -32602; an id that cannot
    // be read is answered with id null. A line that is not JSON already got -32700.

    private static readonly (string StrWhat, string StrMessage, int NCode, string StrIdRaw)[] MalformedMessages =
    {
        ("a line that is not JSON", "{\"jsonrpc\":", -32700, "null"),
        ("a message that is an array", "[]", -32600, "null"),
        ("a message that is a number", "42", -32600, "null"),
        ("a message that is null", "null", -32600, "null"),
        ("an id that is an object", "{\"jsonrpc\":\"2.0\",\"id\":{\"n\":1},\"method\":\"ping\"}", -32600, "null"),
        ("an id that is an array", "{\"jsonrpc\":\"2.0\",\"id\":[1],\"method\":\"ping\"}", -32600, "null"),
        ("an id that is true", "{\"jsonrpc\":\"2.0\",\"id\":true,\"method\":\"ping\"}", -32600, "null"),
        ("a method that is a number", "{\"jsonrpc\":\"2.0\",\"id\":11,\"method\":7}", -32600, "11"),
        ("a method that is an object", "{\"jsonrpc\":\"2.0\",\"id\":\"m-12\",\"method\":{}}", -32600, "\"m-12\""),
        ("initialize params that are an array",
            "{\"jsonrpc\":\"2.0\",\"id\":13,\"method\":\"initialize\",\"params\":[]}", -32602, "13"),
        ("a protocolVersion that is a number",
            "{\"jsonrpc\":\"2.0\",\"id\":14,\"method\":\"initialize\",\"params\":{\"protocolVersion\":20250618}}",
            -32602, "14"),
        ("tools/call params that are a string",
            "{\"jsonrpc\":\"2.0\",\"id\":15,\"method\":\"tools/call\",\"params\":\"slice\"}", -32602, "15"),
        ("a tool name that is a number",
            "{\"jsonrpc\":\"2.0\",\"id\":16,\"method\":\"tools/call\",\"params\":{\"name\":5}}", -32602, "16"),
        ("a tool name that is an array",
            "{\"jsonrpc\":\"2.0\",\"id\":\"n-17\",\"method\":\"tools/call\",\"params\":{\"name\":[\"slice\"]}}",
            -32602, "\"n-17\""),
    };

    public static void McpMalformedMessagesAreAnsweredWithAnError()
    {
        foreach (var (strWhat, strMessage, nCode, strIdRaw) in MalformedMessages)
        {
            System.Text.Json.JsonElement o = OMcp(strMessage);
            string strRaw = o.GetRawText();
            Assert.True(o.TryGetProperty("error", out System.Text.Json.JsonElement oError)
                && oError.GetProperty("code").GetInt32() == nCode, $"{strWhat}: error {nCode} ({strRaw})");
            Assert.True(o.GetProperty("id").GetRawText() == strIdRaw, $"{strWhat}: id {strIdRaw} ({strRaw})");
            Assert.True(!o.TryGetProperty("result", out _), $"{strWhat}: no result beside the error");
        }
    }

    public static void McpRunLoopGoesOnAnsweringAfterEachMalformedMessage()
    {
        var oIn = new StringBuilder();
        for (int i = 0; i < MalformedMessages.Length; i++)
            oIn.Append(MalformedMessages[i].StrMessage).Append('\n')
                .Append($"{{\"jsonrpc\":\"2.0\",\"id\":\"after-{i}\",\"method\":\"tools/list\"}}\n");
        var oOut = new StringWriter();
        ObcSlicerMcp.McpServer.RunLoop(new StringReader(oIn.ToString()), oOut);

        string[] aReplies = oOut.ToString().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        Assert.True(aReplies.Length == 2 * MalformedMessages.Length,
            $"each message, and the tools/list after it, is answered " +
            $"({aReplies.Length} replies to {2 * MalformedMessages.Length} requests)");
        for (int i = 0; i < MalformedMessages.Length; i++)
        {
            System.Text.Json.JsonElement oNext = System.Text.Json.JsonDocument.Parse(aReplies[2 * i + 1]).RootElement;
            Assert.True(oNext.GetProperty("id").GetString() == $"after-{i}"
                && oNext.GetRawText().Contains("\"stage_for_studio\""),
                $"{MalformedMessages[i].StrWhat}: the tools/list after it is answered");
        }
    }

    // A numeric id goes back exactly as the caller wrote it. At 45974c9 an id of 1.0,
    // 1e3, 2^63 or 1.5 threw from GetInt64 and the server exited without a reply (S21).
    // Another spelling could miss the caller's request (1.0 sent back as 1) or match a
    // different one (1e-30 or -0 sent back as 0).

    private static readonly string[] NumericIds =
        { "1.0", "1e3", "9223372036854775808", "1.5", "1e-30", "-0", "1E+2", "9223372036854775807", "7" };

    public static void McpNumericIdsAreSentBackAsWritten()
    {
        foreach (string strId in NumericIds)
        {
            System.Text.Json.JsonElement o = OMcp($"{{\"jsonrpc\":\"2.0\",\"id\":{strId},\"method\":\"ping\"}}");
            string strRaw = o.GetRawText();
            Assert.True(o.TryGetProperty("result", out _) && !o.TryGetProperty("error", out _),
                $"id {strId}: the ping is answered ({strRaw})");
            Assert.True(o.GetProperty("id").GetRawText() == strId, $"id {strId}: sent back as written ({strRaw})");
        }
    }

    // ---- MCP server: tool arguments of the wrong kind ---------------------------
    // Each used to throw from its read, which the server answered as an unexpected
    // fault that "may have done part of its work", or was passed over without a word:
    // a dry_run of "yes" ran the slicer for real. Each is now refused before anything
    // is done, by the argument's name and the kind it must be, never the value sent.

    /// <summary>Arguments for a dry-run slice of a three-byte model, in a fresh folder.
    /// The output folder is not created: a call that writes anything creates it.</summary>
    private static (Dictionary<string, object?> OArgs, string StrOut) OSliceDryRun(string strPrefix)
    {
        string strDir = Directory.CreateTempSubdirectory(strPrefix).FullName;
        File.WriteAllBytes(Path.Combine(strDir, "part.stl"), new byte[] { 9, 9, 9 });
        File.WriteAllText(Path.Combine(strDir, "mach.json"), "{}");
        File.WriteAllText(Path.Combine(strDir, "proc.json"), "{}");
        string strOut = Path.Combine(strDir, "out");
        return (new Dictionary<string, object?>
        {
            ["model"] = Path.Combine(strDir, "part.stl"),
            ["machine"] = Path.Combine(strDir, "mach.json"),
            ["process"] = Path.Combine(strDir, "proc.json"),
            ["outdir"] = strOut,
            ["dry_run"] = true,
        }, strOut);
    }

    private static string StrToolCall(long nId, string strTool, object? oArgs)
        => System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = nId,
            ["method"] = "tools/call",
            ["params"] = new Dictionary<string, object?> { ["name"] = strTool, ["arguments"] = oArgs },
        });

    private static Dictionary<string, object?> OWith(Dictionary<string, object?> oArgs, string strKey, object? oValue)
    {
        oArgs[strKey] = oValue;
        return oArgs;
    }

    /// <summary>The text of a tools/call reply.</summary>
    private static string StrReplyText(System.Text.Json.JsonElement oReply)
        => oReply.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;

    public static void McpSliceTakesAWholePlateNumberInAnySpelling()
    {
        // Also the control for the refusals below: unspoiled, the arguments slice.
        foreach (string? strPlate in new[] { null, "2", "2.0", "2e0" })
        {
            var (oArgs, strOut) = OSliceDryRun("obcslice-argkind");
            if (strPlate is not null)
                oArgs["plate"] = System.Text.Json.JsonDocument.Parse(strPlate).RootElement;
            System.Text.Json.JsonElement oReply = OMcp(StrToolCall(1, "slice", oArgs));
            Assert.True(!oReply.GetProperty("result").GetProperty("isError").GetBoolean() && Directory.Exists(strOut),
                $"plate {strPlate ?? "absent"}: the dry run slices ({StrReplyText(oReply)})");
        }
    }

    public static void McpWrongTypeArgumentsAreRefusedByName()
    {
        const string StrNotAnObject = "The tool's arguments must be a JSON object.";
        const string StrFilaments = "Argument 'filaments' must be an array of strings.";
        const string StrPlate = "Argument 'plate' must be a whole number that fits in 32 bits.";
        var aCases = new (string StrWhat, string StrTool, Func<Dictionary<string, object?>, object?> OSpoil,
            string StrRefusal, string StrSent)[]
        {
            ("slice arguments that are an array", "slice",
                _ => new[] { "zq-sent-1" }, StrNotAnObject, "zq-sent-1"),
            ("stage_for_studio arguments that are a string", "stage_for_studio",
                _ => "zq-sent-2", StrNotAnObject, "zq-sent-2"),
            ("a filament that is a number", "slice",
                o => OWith(o, "filaments", new object[] { 48213 }), StrFilaments, "48213"),
            ("filaments that are one string", "slice",
                o => OWith(o, "filaments", "zq-sent-4.json"), StrFilaments, "zq-sent-4"),
            ("an override value that is a number", "slice",
                o => OWith(o, "overrides", new Dictionary<string, object?> { ["layer_height"] = 48215 }),
                "Argument 'overrides' must be an object whose values are strings.", "48215"),
            ("a plate of 1.5", "slice", o => OWith(o, "plate", 1.5), StrPlate, "1.5"),
            ("a plate of 99999999999", "slice", o => OWith(o, "plate", 99999999999L), StrPlate, "99999999999"),
            ("a plate that is a string", "slice", o => OWith(o, "plate", "zq-sent-6"), StrPlate, "zq-sent-6"),
            ("a dry_run of \"yes\"", "slice",
                o => OWith(o, "dry_run", "yes"), "Argument 'dry_run' must be true or false.", "yes"),
        };

        foreach (var (strWhat, strTool, oSpoil, strRefusal, strSent) in aCases)
        {
            var (oArgs, strOut) = OSliceDryRun("obcslice-argkind");
            System.Text.Json.JsonElement oReply = OMcp(StrToolCall(1, strTool, oSpoil(oArgs)));
            string strText = StrReplyText(oReply);
            Assert.True(oReply.GetProperty("result").GetProperty("isError").GetBoolean() && strText == strRefusal,
                $"{strWhat}: refused with \"{strRefusal}\" (got \"{strText}\")");
            Assert.True(!oReply.GetRawText().Contains(strSent), $"{strWhat}: the reply does not repeat the value sent");
            Assert.True(!Directory.Exists(strOut), $"{strWhat}: nothing was written");
        }
    }

    public static void McpSliceFaultIsAnsweredAndTheNextRequestToo()
    {
        // Pull request 5's tests reach the catch for unexpected faults only through
        // stage_for_studio. Here slice reaches it: its output folder is an existing file,
        // so creating the folder throws an IOException, which the tool does not expect.
        var (oArgs, strOut) = OSliceDryRun("obcslice-slicefault");
        File.WriteAllText(strOut, "a file where the output folder goes");
        string strInput = StrToolCall(1, "slice", oArgs) + "\n"
            + "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}\n";
        var oOut = new StringWriter();
        string strStderr = StrCaptureStderr(() => ObcSlicerMcp.McpServer.RunLoop(new StringReader(strInput), oOut));

        string[] aReplies = oOut.ToString().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        Assert.True(aReplies.Length == 2, $"two requests, two replies (got {aReplies.Length})");
        System.Text.Json.JsonElement oFirst = System.Text.Json.JsonDocument.Parse(aReplies[0]).RootElement;
        string strText = StrReplyText(oFirst);
        Assert.True(oFirst.GetProperty("id").GetInt64() == 1
            && oFirst.GetProperty("result").GetProperty("isError").GetBoolean()
            && strText.Contains("unexpected IOException"), $"the failed slice is answered with isError ({strText})");
        Assert.True(strStderr.Contains("tools/call 'slice' failed") && strStderr.Contains("IOException"),
            $"the tool and the exception are on stderr ({strStderr})");
        System.Text.Json.JsonElement oSecond = System.Text.Json.JsonDocument.Parse(aReplies[1]).RootElement;
        Assert.True(oSecond.GetProperty("id").GetInt64() == 2 && oSecond.GetRawText().Contains("\"slice\""),
            "the next request, tools/list, is answered too");
    }

    // ---- MCP server: a stderr that nobody reads ---------------------------------

    /// <summary>A writer whose every write waits until the gate opens, as a write to a
    /// full pipe waits until the other end reads.</summary>
    private sealed class BlockingWriter(ManualResetEventSlim oGate) : TextWriter
    {
        private readonly StringBuilder _oText = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char c) => Write(c.ToString());

        public override void Write(string? str)
        {
            oGate.Wait();
            lock (_oText)
                _oText.Append(str);
        }

        public override void WriteLine(string? str) => Write(str + "\n");

        public override string ToString()
        {
            lock (_oText)
                return _oText.ToString();
        }
    }

    public static void McpRepliesAreNotHeldUpByAStderrNobodyReads()
    {
        // With stderr piped and never read, the server answered three failing calls and
        // held the fourth's reply (S21): each call waited for its stderr write to finish.
        StageFixture oFix = OStageFixture();
        EditRecord(oFix, oRec => oRec.Remove("degradations"));   // each call now fails unexpectedly
        int nCalls = ObcSlicerMcp.DiagnosticLog.NCapacity + 3;
        long nDroppedBefore = ObcSlicerMcp.DiagnosticLog.NDropped;
        var astrReplies = new string?[nCalls];
        var oGate = new ManualResetEventSlim(false);
        var oStop = new CancellationTokenSource();
        var oBlocked = new BlockingWriter(oGate);
        TextWriter oOriginal = Console.Error;
        bool bAnswered, bDrained;
        Console.SetError(oBlocked);
        try
        {
            Task oCalls = Task.Run(() =>
            {
                for (int i = 0; i < nCalls && !oStop.IsCancellationRequested; i++)
                    astrReplies[i] = ObcSlicerMcp.McpServer.StrHandleMessage(StrStageCall(i, oFix));
            });
            bAnswered = oCalls.Wait(TimeSpan.FromSeconds(10));
        }
        finally
        {
            oStop.Cancel();
            oGate.Set();
            bDrained = ObcSlicerMcp.DiagnosticLog.BWaitIdle(TimeSpan.FromSeconds(10));
            Console.SetError(oOriginal);
        }

        Assert.True(bAnswered, $"all {nCalls} failing calls are answered while stderr is not read");
        string[] astrTexts = new string[nCalls];
        for (int i = 0; i < nCalls; i++)
        {
            System.Text.Json.JsonElement o = System.Text.Json.JsonDocument.Parse(astrReplies[i]!).RootElement;
            Assert.True(o.GetProperty("id").GetInt64() == i && o.GetProperty("result").GetProperty("isError").GetBoolean(),
                $"call {i} is answered with isError");
            astrTexts[i] = StrReplyText(o);
        }
        // The writer holds one line and the queue NCapacity more, so at least two find no
        // room. Each is counted, and each such call's reply says its details were dropped.
        long nDropped = ObcSlicerMcp.DiagnosticLog.NDropped - nDroppedBefore;
        int nSaidSo = astrTexts.Count(str => str.Contains("details were dropped"));
        Assert.True(nDropped >= 2 && nSaidSo == nDropped,
            $"each line that found no room is counted ({nDropped}) and its reply says so ({nSaidSo})");

        // Once stderr is read again, the lines that waited go out, with the count of the rest.
        Assert.True(bDrained, "the waiting lines go out once stderr is read");
        string strStderr = oBlocked.ToString();
        int nWritten = System.Text.RegularExpressions.Regex.Matches(strStderr, "tools/call 'stage_for_studio' failed").Count;
        long nReported = System.Text.RegularExpressions.Regex
            .Matches(strStderr, @"(\d+) diagnostic line\(s\) dropped").Sum(m => long.Parse(m.Groups[1].Value));
        Assert.True(nWritten == nCalls - nDropped && nReported == nDropped,
            $"stderr gets {nCalls - nDropped} lines and a count of {nDropped} dropped (got {nWritten} and {nReported})");
    }

    // ---- MCP server: staging leaves both files or neither -----------------------
    // stage_for_studio copied the G-code and then its record. When the record's copy
    // failed, the G-code was left staged alone, with no record beside it to attest it.

    private static string StrStagedGcodeName(StageFixture oFix)
        => $"{new string('a', 12)}-{SliceRecord.StrHashFile(oFix.StrGcode)[..12]}.gcode";   // ORecord's design hash

    private static string StrStagedRecordName(StageFixture oFix)
        => SliceRecord.StrHashFile(oFix.StrRecord) + ".slice.json";

    /// <summary>Stages the fixture, which must fail, and returns the names of the files
    /// then in the staging folder.</summary>
    private static string[] AStrLeftByFailedStaging(StageFixture oFix)
    {
        System.Text.Json.JsonElement oReply = default;
        StrCaptureStderr(() => oReply = OMcp(StrStageCall(1, oFix)));
        Assert.True(oReply.GetProperty("result").GetProperty("isError").GetBoolean(),
            $"the staging fails ({StrReplyText(oReply)})");
        return Directory.GetFiles(oFix.StrStaging).Select(str => Path.GetFileName(str))
            .Order(StringComparer.Ordinal).ToArray();
    }

    public static void McpStageLeavesNeitherFileWhenTheRecordCannotBePlaced()
    {
        StageFixture oFix = OStageFixture();
        // A folder by the record's name, so the record cannot be put there.
        Directory.CreateDirectory(Path.Combine(oFix.StrStaging, StrStagedRecordName(oFix)));
        string[] astrLeft = AStrLeftByFailedStaging(oFix);
        Assert.True(astrLeft.Length == 0, $"no file is left in the staging folder (found: {string.Join(", ", astrLeft)})");
    }

    public static void McpStageTakesItsRecordBackWhenTheGcodeCannotBePlaced()
    {
        StageFixture oFix = OStageFixture();
        // A folder by the G-code's name. The record goes in first, so it must come out again.
        Directory.CreateDirectory(Path.Combine(oFix.StrStaging, StrStagedGcodeName(oFix)));
        string[] astrLeft = AStrLeftByFailedStaging(oFix);
        Assert.True(astrLeft.Length == 0, $"no file is left in the staging folder (found: {string.Join(", ", astrLeft)})");
    }

    public static void McpStageKeepsARecordAnEarlierStagingPlaced()
    {
        // The record's name is its own hash, so another plate's staging may rest on it.
        // A failed staging takes out only a record it put there itself.
        StageFixture oFix = OStageFixture();
        Directory.CreateDirectory(oFix.StrStaging);
        File.Copy(oFix.StrRecord, Path.Combine(oFix.StrStaging, StrStagedRecordName(oFix)));
        Directory.CreateDirectory(Path.Combine(oFix.StrStaging, StrStagedGcodeName(oFix)));
        string[] astrLeft = AStrLeftByFailedStaging(oFix);
        Assert.True(astrLeft.Length == 1 && astrLeft[0] == StrStagedRecordName(oFix),
            $"the record staged before stays, and nothing else is left (found: {string.Join(", ", astrLeft)})");
    }

    // ---- obcslicer-ui server handlers ---------------------------------------

    public static void UiSliceHandlerDryRun()
    {
        string strDir = Directory.CreateTempSubdirectory("ui-slice").FullName;
        string strModel = Path.Combine(strDir, "part.stl");
        File.WriteAllBytes(strModel, new byte[] { 1, 2, 3 });
        File.WriteAllText(Path.Combine(strDir, "mach.json"), "{}");
        File.WriteAllText(Path.Combine(strDir, "proc.json"), "{}");
        string strBody = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["model"] = strModel,
            ["machine"] = Path.Combine(strDir, "mach.json"),
            ["process"] = Path.Combine(strDir, "proc.json"),
            ["outdir"] = Path.Combine(strDir, "out"),
            ["dry_run"] = true,
        });
        (int nStatus, string strJson) = ObcSlicerUi.Server.Slice(strBody);
        Assert.True(nStatus == 200, $"dry-run slice handler 200, got {nStatus}: {strJson}");
        Assert.True(strJson.Contains("\"dry_run\""), "record degradations surface in response");
    }

    public static void UiCompileHandlerSurfacesRefusal()
    {
        string strDir = Directory.CreateTempSubdirectory("ui-c3mf").FullName;
        string strManifest = Path.Combine(strDir, "m.json");
        File.WriteAllText(strManifest, "{ \"output\": \"x.3mf\", \"parts\": [] }");
        (int nStatus, string strJson) = ObcSlicerUi.Server.Compile3mf(
            System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["manifest_path"] = strManifest,
            }));
        Assert.True(nStatus == 422, $"invalid manifest → 422, got {nStatus}");
        Assert.True(strJson.Contains("parts"), "refusal message passed through verbatim");
    }

    public static void UiStageHandlerMapsToolErrors()
    {
        (int nStatus, string strJson) = ObcSlicerUi.Server.StageOrPropose("stage_for_studio",
            "{\"gcode\":\"Z:\\\\nope.gcode\",\"slice_record\":\"Z:\\\\nope.json\",\"staging_dir\":\"Z:\\\\s\"}");
        Assert.True(nStatus == 422, $"missing files → 422, got {nStatus}");
        Assert.True(strJson.Contains("not found"), "tool error text surfaced");
    }

    /// <summary>S13: the staged file's name starts with the first 12 characters of
    /// the design hash in the record the caller names. A record whose hash is not
    /// 64 lowercase hex characters (SLICE-RECORD.md rule 4), or that carries none,
    /// is refused for that before anything is copied, through the MCP tool and
    /// through the GUI's stage handler, which runs the same tool. A record with no
    /// design provenance still stages under its model's hash.</summary>
    public static void StageRefusesADesignHashThatIsNotLowercaseHex()
    {
        string strDir = Directory.CreateTempSubdirectory("obcslice-stage-name").FullName;
        string strGcode = Path.Combine(strDir, "plate_1.gcode");
        File.WriteAllText(strGcode, "G28\n");
        string strGcodeSha = SliceRecord.StrHashFile(strGcode);
        string strRecord = Encoding.ASCII.GetString(
            ORecord(new[] { new SliceRecord.OutputRef("plate_1.gcode", strGcodeSha, 1) }).ToCanonicalBytes());
        string strStaging = Path.Combine(strDir, "a", "b", "staging");
        string strEscape = "../../escape" + new string('0', 52);

        // ORecord's record with one edit to its inputs, written beside the G-code.
        string StrWriteRecord(string strName, Action<System.Text.Json.Nodes.JsonObject> fnEdit)
        {
            var oRecord = System.Text.Json.Nodes.JsonNode.Parse(strRecord)!;
            fnEdit(oRecord["inputs"]!.AsObject());
            string strPath = Path.Combine(strDir, strName);
            File.WriteAllText(strPath, oRecord.ToJsonString());
            return strPath;
        }
        string StrArgs(string strRecordPath, string strTo) => System.Text.Json.JsonSerializer.Serialize(
            new Dictionary<string, object?> { ["gcode"] = strGcode, ["slice_record"] = strRecordPath, ["staging_dir"] = strTo });

        // The tool takes the design hash from the ODC design artifact, or from the model
        // when the record has no design provenance, so a hostile value goes in each place.
        // The escape hash is 64 characters long, so a length check alone lets it through;
        // "abc" is too short to take 12 characters from; the uppercase one is hex, but
        // not what obcslice writes. The last two carry no hash the tool can read.
        var aCases = new (string strCase, Action<System.Text.Json.Nodes.JsonObject> fnEdit)[]
        {
            ("design hash '../../escape' and 52 zeros", o => o["design_provenance"]!["artifact_sha256"] = strEscape),
            ("design hash 'abc'", o => o["design_provenance"]!["artifact_sha256"] = "abc"),
            ("an uppercase design hash", o => o["design_provenance"]!["artifact_sha256"] = new string('A', 64)),
            ("no design provenance and model hash '../../escape' and 52 zeros",
             o => { o.Remove("design_provenance"); o["model"]!["sha256"] = strEscape; }),
            ("no design provenance and a number for the model hash",
             o => { o.Remove("design_provenance"); o["model"]!["sha256"] = 42; }),
            ("no design provenance and no model", o => { o.Remove("design_provenance"); o.Remove("model"); }),
        };
        foreach (var (strCase, fnEdit) in aCases)
        {
            string strArgs = StrArgs(StrWriteRecord("hostile.slice.json", fnEdit), strStaging);

            // Refused for the hash, not for some other fault in the edited record.
            var o = OMcp("{\"jsonrpc\":\"2.0\",\"id\":8,\"method\":\"tools/call\"," +
                $"\"params\":{{\"name\":\"stage_for_studio\",\"arguments\":{strArgs}}}}}");
            Assert.True(o.GetProperty("result").GetProperty("isError").GetBoolean()
                        && o.GetRawText().Contains("design hash is not 64 lowercase hex"),
                $"MCP stage refuses a record with {strCase}, for its hash: {o.GetRawText()}");
            (int nStatus, string strJson) = ObcSlicerUi.Server.StageOrPropose("stage_for_studio", strArgs);
            Assert.True(nStatus == 422 && strJson.Contains("design hash is not 64 lowercase hex"),
                $"GUI stage refuses a record with {strCase} with 422, got {nStatus}: {strJson}");
        }

        string strEscaped = Path.GetFullPath(Path.Combine(strStaging, $"../../escape-{strGcodeSha[..12]}.gcode"));
        Assert.True(!File.Exists(strEscaped), $"no G-code two folders above the staging folder ({strEscaped})");
        Assert.True(!Directory.Exists(strStaging) || !Directory.EnumerateFileSystemEntries(strStaging).Any(),
            "nothing staged");

        // The control: with no design provenance, a record stages under its model's hash,
        // which differs here from the design artifact's 'a'*64, so the name shows which was read.
        string strModelSha = string.Concat(Enumerable.Repeat("0123456789abcdef", 4));
        string strStagingOk = Path.Combine(strDir, "staging-ok");
        string strArgsOk = StrArgs(StrWriteRecord("model-only.slice.json",
            o => { o.Remove("design_provenance"); o["model"]!["sha256"] = strModelSha; }), strStagingOk);
        var oOk = OMcp("{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"tools/call\"," +
            $"\"params\":{{\"name\":\"stage_for_studio\",\"arguments\":{strArgsOk}}}}}");
        Assert.True(!oOk.GetProperty("result").GetProperty("isError").GetBoolean(),
            $"a record with no design provenance and a good model hash stages: {oOk.GetRawText()}");
        Assert.True(File.Exists(Path.Combine(strStagingOk, $"0123456789ab-{strGcodeSha[..12]}.gcode")),
            "staged under the model hash's first 12 characters");
    }

    /// <summary>S9: the GUI's page holds the run's token, so nothing the server or the
    /// studio sends may become markup or script there: the page builds each element and
    /// adds what it is sent as text. This scans the shipped page's source for the names
    /// of browser calls and properties that parse a string as HTML, run it as script, or
    /// load it as an address. A call it does not list would pass, so it guards the fix
    /// rather than proving it; the measurement is the headless-browser run recorded in
    /// the CHANGELOG.</summary>
    public static void UiPageUsesNoCallThatParsesOrRunsText()
    {
        string strHtml = Path.Combine(AppContext.BaseDirectory, "ui.html");
        Assert.True(File.Exists(strHtml), $"the page ships beside the binary ({strHtml})");
        string strPage = File.ReadAllText(strHtml);
        foreach (string strSink in new[]
                 {
                     // Parse a string as HTML ("HTMLUnsafe" covers setHTMLUnsafe and parseHTMLUnsafe).
                     "innerHTML", "outerHTML", "insertAdjacentHTML", "document.write",
                     "createContextualFragment", "parseFromString", "HTMLUnsafe", "srcdoc",
                     // Run a string as script, or load it as an address.
                     "eval(", "Function(", "setAttribute(", "javascript:", ".href", ".src",
                 })
            Assert.True(!strPage.Contains(strSink), $"the page does not use {strSink}");
    }

    // ---- operator-pinned values: the program to run and the address to post to
    // come from the operator's environment, never from a caller (studio plan,
    // house rule 14; red-team ERR-03 and AUT-09).

    private static void WithEnv(Dictionary<string, string?> oEnv, Action oBody)
    {
        var oSaved = oEnv.Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        foreach (var (k, v) in oEnv)
            Environment.SetEnvironmentVariable(k, v);
        try { oBody(); }
        finally
        {
            foreach (var (k, v) in oSaved)
                Environment.SetEnvironmentVariable(k, v);
        }
    }

    /// <summary>A stand-in program that only leaves a marker file when run.</summary>
    private static string StrMarkerProgram(string strDir, string strMarker)
    {
        if (OperatingSystem.IsWindows())
        {
            string strCmd = Path.Combine(strDir, "marker.cmd");
            File.WriteAllText(strCmd, $"@echo off\r\necho ran> \"{strMarker}\"\r\n");
            return strCmd;
        }
        string strSh = Path.Combine(strDir, "marker.sh");
        File.WriteAllText(strSh, $"#!/bin/sh\necho ran > '{strMarker}'\n");
        File.SetUnixFileMode(strSh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return strSh;
    }

    /// <summary>Inputs that pass SliceOperation's existence checks, so the only
    /// thing between the request and a process start is the slicer path.</summary>
    private static Dictionary<string, object?> OSliceInputs(string strDir)
    {
        string strModel = Path.Combine(strDir, "part.stl");
        File.WriteAllBytes(strModel, new byte[] { 7, 7, 7 });
        File.WriteAllText(Path.Combine(strDir, "mach.json"), "{}");
        File.WriteAllText(Path.Combine(strDir, "proc.json"), "{}");
        return new Dictionary<string, object?>
        {
            ["model"] = strModel,
            ["machine"] = Path.Combine(strDir, "mach.json"),
            ["process"] = Path.Combine(strDir, "proc.json"),
            ["outdir"] = Path.Combine(strDir, "out"),
        };
    }

    private static System.Text.Json.JsonElement OCallTool(string strTool, Dictionary<string, object?> oArgs)
        => OMcp("{\"jsonrpc\":\"2.0\",\"id\":40,\"method\":\"tools/call\",\"params\":{\"name\":\"" + strTool +
            "\",\"arguments\":" + System.Text.Json.JsonSerializer.Serialize(oArgs) + "}}");

    /// <summary>Local listener standing in for an address a caller names. It
    /// records every request it receives (headers included) before answering.</summary>
    private sealed class StandInListener : IDisposable
    {
        private readonly System.Net.Sockets.TcpListener _oListener = new(System.Net.IPAddress.Loopback, 0);
        private readonly List<string> _astrReceived = new();

        public StandInListener()
        {
            _oListener.Start();
            _ = Task.Run(Loop);
        }

        public string StrUrl => $"http://127.0.0.1:{((System.Net.IPEndPoint)_oListener.LocalEndpoint).Port}";

        public string[] Received { get { lock (_astrReceived) return _astrReceived.ToArray(); } }

        private async Task Loop()
        {
            while (true)
            {
                System.Net.Sockets.TcpClient oClient;
                try { oClient = await _oListener.AcceptTcpClientAsync(); }
                catch { return; } // stopped
                using (oClient)
                {
                    var oStream = oClient.GetStream();
                    var oReader = new StreamReader(oStream, Encoding.ASCII);
                    var oHead = new StringBuilder();
                    int nLength = 0;
                    for (string? strLine = await oReader.ReadLineAsync();
                         !string.IsNullOrEmpty(strLine); strLine = await oReader.ReadLineAsync())
                    {
                        oHead.AppendLine(strLine);
                        if (strLine.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                            nLength = int.Parse(strLine[15..].Trim());
                    }
                    char[] ac = new char[nLength];
                    int nRead = 0;
                    while (nRead < nLength)
                    {
                        int n = await oReader.ReadAsync(ac, nRead, nLength - nRead);
                        if (n == 0) break;
                        nRead += n;
                    }
                    lock (_astrReceived) _astrReceived.Add(oHead + "\n" + new string(ac, 0, nRead));
                    byte[] ab = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n" +
                        "Content-Length: 27\r\nConnection: close\r\n\r\n{\"confirmation_id\":\"stand\"}");
                    await oStream.WriteAsync(ab);
                }
            }
        }

        public void Dispose() => _oListener.Stop();
    }

    public static void McpToolSchemasCarryNoProgramOrAddress()
    {
        string strJson = OMcp("{\"jsonrpc\":\"2.0\",\"id\":41,\"method\":\"tools/list\"}").GetRawText();
        Assert.True(!strJson.Contains("\"slicer\""), "no tool schema offers 'slicer'");
        Assert.True(!strJson.Contains("\"studio_url\""), "no tool schema offers 'studio_url'");
        Assert.True(!strJson.Contains("\"fieldengine\""), "no tool schema offers 'fieldengine'");
    }

    public static void McpSliceRefusesCallerNamedSlicer()
    {
        string strDir = Directory.CreateTempSubdirectory("obcslice-pin").FullName;
        string strMarker = Path.Combine(strDir, "ran.txt");
        var oArgs = OSliceInputs(strDir);
        oArgs["slicer"] = StrMarkerProgram(strDir, strMarker);
        System.Text.Json.JsonElement o = default;
        WithEnv(new() { ["OBCSLICE_ORCA"] = null }, () => o = OCallTool("slice", oArgs));
        Assert.True(!File.Exists(strMarker), "program named by the caller was not run");
        Assert.True(o.GetProperty("result").GetProperty("isError").GetBoolean(), "slice with 'slicer' is an error");
        // The refusal's own wording: with OBCSLICE_ORCA unset, an ignored 'slicer'
        // also fails, with an error that mentions both words (review entry S4).
        string strText = o.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.True(strText.Contains("Argument 'slicer' is refused") && strText.Contains("OBCSLICE_ORCA"),
            $"refusal names the argument and the operator setting: {strText}");
    }

    /// <summary>The decoded "error" of a GUI handler's JSON reply ("" if none).</summary>
    private static string StrUiError(string strJson)
    {
        using var oDoc = System.Text.Json.JsonDocument.Parse(strJson);
        return oDoc.RootElement.TryGetProperty("error", out var e) ? e.GetString() ?? "" : "";
    }

    public static void McpSliceRunsOnlyTheOperatorSlicer()
    {
        string strDir = Directory.CreateTempSubdirectory("obcslice-pin-ok").FullName;
        string strMarker = Path.Combine(strDir, "ran.txt");
        string strProgram = StrMarkerProgram(strDir, strMarker);
        System.Text.Json.JsonElement o = default;
        WithEnv(new() { ["OBCSLICE_ORCA"] = strProgram }, () => o = OCallTool("slice", OSliceInputs(strDir)));
        Assert.True(File.Exists(strMarker), $"operator's OBCSLICE_ORCA program ran: {o.GetRawText()}");
    }

    public static void UiSliceRefusesBodyNamedSlicer()
    {
        string strDir = Directory.CreateTempSubdirectory("ui-pin").FullName;
        string strMarker = Path.Combine(strDir, "ran.txt");
        var oBody = OSliceInputs(strDir);
        oBody["slicer"] = StrMarkerProgram(strDir, strMarker);
        (int nStatus, string strJson) = (0, "");
        WithEnv(new() { ["OBCSLICE_ORCA"] = null },
            () => (nStatus, strJson) = ObcSlicerUi.Server.Slice(System.Text.Json.JsonSerializer.Serialize(oBody)));
        Assert.True(!File.Exists(strMarker), "program named in the request body was not run");
        Assert.True(nStatus == 422 && StrUiError(strJson).Contains("Argument 'slicer' is refused")
                && StrUiError(strJson).Contains("OBCSLICE_ORCA"),
            $"refused with 422 naming 'slicer', got {nStatus}: {strJson}");
    }

    /// <summary>A stand-in program that writes the arguments it was given.</summary>
    private static string StrArgsProgram(string strDir, string strRecord)
    {
        if (OperatingSystem.IsWindows())
        {
            string strCmd = Path.Combine(strDir, "engine.cmd");
            File.WriteAllText(strCmd, $"@echo off\r\necho %*> \"{strRecord}\"\r\n");
            return strCmd;
        }
        string strSh = Path.Combine(strDir, "engine.sh");
        File.WriteAllText(strSh, $"#!/bin/sh\necho \"$@\" > '{strRecord}'\n");
        File.SetUnixFileMode(strSh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return strSh;
    }

    public static void UiFieldCompileRefusesBodyNamedEngine()
    {
        string strDir = Directory.CreateTempSubdirectory("ui-field-pin").FullName;
        string strCallerMarker = Path.Combine(strDir, "caller-ran.txt");
        string strOperatorRecord = Path.Combine(strDir, "operator-ran.txt");
        string strSpec = Path.Combine(strDir, "spec", "part.field.json");
        var oBody = new Dictionary<string, object?>
        {
            ["spec_path"] = strSpec,
            ["outdir"] = Path.Combine(strDir, "out"),
            ["spec_text"] = "{}",
            ["fieldengine"] = StrMarkerProgram(strDir, strCallerMarker),
        };
        (int nStatus, string strJson) = (0, "");
        WithEnv(new() { ["OBCSLICE_FIELDENGINE"] = StrArgsProgram(strDir, strOperatorRecord) },
            () => (nStatus, strJson) = ObcSlicerUi.Server.FieldCompile(System.Text.Json.JsonSerializer.Serialize(oBody)));
        Assert.True(!File.Exists(strCallerMarker), "program named in the request body was not run");
        Assert.True(!File.Exists(strOperatorRecord), "a refused request starts no engine at all");
        Assert.True(!File.Exists(strSpec), "a refused request writes no spec");
        Assert.True(nStatus == 422 && StrUiError(strJson).Contains("Argument 'fieldengine' is refused")
                && StrUiError(strJson).Contains("OBCSLICE_FIELDENGINE"),
            $"refused with 422 naming 'fieldengine', got {nStatus}: {strJson}");
    }

    public static void UiFieldCompileRunsOnlyTheOperatorEngine()
    {
        string strDir = Directory.CreateTempSubdirectory("ui-field-ok").FullName;
        string strRecord = Path.Combine(strDir, "engine-args.txt");
        string strSpec = Path.Combine(strDir, "part.field.json");
        string strOut = Path.Combine(strDir, "out");
        string strBody = System.Text.Json.JsonSerializer.Serialize(new { spec_path = strSpec, outdir = strOut, spec_text = "{}" });
        (int nStatus, string strJson) = (0, "");
        WithEnv(new() { ["OBCSLICE_FIELDENGINE"] = StrArgsProgram(strDir, strRecord) },
            () => (nStatus, strJson) = ObcSlicerUi.Server.FieldCompile(strBody));
        Assert.True(File.Exists(strRecord), $"operator's OBCSLICE_FIELDENGINE program ran: {nStatus} {strJson}");
        string strArgs = File.ReadAllText(strRecord).Replace("\"", "").Trim();
        Assert.Equal($"compile --spec {strSpec} --outdir {strOut}", strArgs);
        Assert.True(nStatus == 200, $"exit 0 → 200, got {nStatus}: {strJson}");
    }

    private const string StrToken = "stand-in-token-6d1f";

    public static void McpProposeRefusesCallerNamedStudio()
    {
        using var oCaller = new StandInListener();
        using var oOperator = new StandInListener();
        foreach (string strTool in new[] { "propose_upload", "propose_print" })
        {
            System.Text.Json.JsonElement o = default;
            WithEnv(new() { ["OBCSLICE_STUDIO"] = oOperator.StrUrl, ["OBCSLICE_STUDIO_TOKEN"] = StrToken },
                () => o = OCallTool(strTool, new() { ["filename"] = "x.gcode", ["studio_url"] = oCaller.StrUrl }));
            Assert.True(o.GetProperty("result").GetProperty("isError").GetBoolean(), $"{strTool} with studio_url is an error");
            Assert.True(o.GetRawText().Contains("studio_url") && o.GetRawText().Contains("OBCSLICE_STUDIO"),
                $"{strTool} refusal names the argument and the operator setting");
        }
        Assert.True(oCaller.Received.Length == 0, $"caller-named address received {oCaller.Received.Length} request(s)");
        Assert.True(oOperator.Received.Length == 0, "a refused call reaches no studio at all");
    }

    public static void McpProposeSendsTokenOnlyToOperatorStudio()
    {
        using var oOperator = new StandInListener();
        System.Text.Json.JsonElement o = default;
        WithEnv(new() { ["OBCSLICE_STUDIO"] = oOperator.StrUrl, ["OBCSLICE_STUDIO_TOKEN"] = StrToken },
            () => o = OCallTool("propose_upload", new() { ["filename"] = "x.gcode" }));
        Assert.True(!o.GetProperty("result").GetProperty("isError").GetBoolean(), $"propose ok: {o.GetRawText()}");
        Assert.True(oOperator.Received.Length == 1 && oOperator.Received[0].Contains(StrToken)
            && oOperator.Received[0].StartsWith("POST /api/propose "), "operator's studio got the proposal and token");
    }

    public static void UiProposeRefusesBodyNamedStudio()
    {
        using var oCaller = new StandInListener();
        foreach (string strTool in new[] { "propose_upload", "propose_print" })
        {
            (int nStatus, string strJson) = (0, "");
            WithEnv(new() { ["OBCSLICE_STUDIO_TOKEN"] = StrToken }, () => (nStatus, strJson) =
                ObcSlicerUi.Server.StageOrPropose(strTool, System.Text.Json.JsonSerializer.Serialize(
                    new Dictionary<string, object?> { ["filename"] = "x.gcode", ["studio_url"] = oCaller.StrUrl })));
            Assert.True(nStatus == 422 && strJson.Contains("studio_url"),
                $"{strTool}: refused with 422 naming 'studio_url', got {nStatus}: {strJson}");
        }
        Assert.True(oCaller.Received.Length == 0,
            $"caller-named address received {oCaller.Received.Length} request(s), token included");
    }

    /// <summary>The GUI server over a real socket: a page from another origin,
    /// a rebound Host, a non-JSON write and a wrong method are refused before
    /// any handler runs; the page's own same-origin JSON call still works.</summary>
    private const string StrUiToken = "stand-in-ui-token-3c9a";

    /// <summary>Starts the GUI server on a free loopback port with the stand-in
    /// token and waits until its page answers. Returns the base address and the
    /// config path the server writes.</summary>
    private static (string StrBase, string StrConfig, string StrHtml) UiServerStarted(string strName)
    {
        var oProbe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        oProbe.Start();
        int nPort = ((System.Net.IPEndPoint)oProbe.LocalEndpoint).Port;
        oProbe.Stop();
        string strDir = Directory.CreateTempSubdirectory(strName).FullName;
        string strHtml = Path.Combine(strDir, "ui.html");
        File.WriteAllText(strHtml, "<html>stand-in page</html>");
        string strConfig = Path.Combine(strDir, "cfg", "ui-config.json");
        new Thread(() => new ObcSlicerUi.Server(strHtml, strConfig, StrUiToken).Run(nPort, false)) { IsBackground = true }.Start();

        string strBase = $"http://127.0.0.1:{nPort}";
        using var oClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        for (int i = 0; ; i++)
        {
            try { if (oClient.GetAsync(strBase + "/").Result.IsSuccessStatusCode) break; }
            catch (AggregateException) when (i < 50) { }
            Thread.Sleep(100);
        }
        return (strBase, strConfig, strHtml);
    }

    public static void UiServerRefusesForeignOriginsAndSimpleRequests()
    {
        (string strBase, string strConfig, _) = UiServerStarted("ui-guard");
        int nPort = new Uri(strBase).Port;
        using var oClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        int NPost(string strBody, string? strContentType, string? strOrigin, string? strHost = null, string strMethod = "POST")
        {
            var oReq = new HttpRequestMessage(new HttpMethod(strMethod), strBase + "/api/config")
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes(strBody)),
            };
            oReq.Headers.TryAddWithoutValidation(ObcSlicerUi.Server.StrTokenHeader, StrUiToken);
            if (strContentType is not null)
                oReq.Content.Headers.TryAddWithoutValidation("Content-Type", strContentType);
            if (strOrigin is not null)
                oReq.Headers.TryAddWithoutValidation("Origin", strOrigin);
            if (strHost is not null)
                oReq.Headers.Host = strHost;
            return (int)oClient.Send(oReq).StatusCode;
        }

        string strOwn = strBase;
        int n = NPost("{\"a\":1}", "text/plain;charset=UTF-8", "http://evil.example");
        Assert.True(n == 403 && !File.Exists(strConfig), $"foreign-origin simple POST refused, got {n}");
        n = NPost("{\"a\":2}", "application/json", "http://evil.example");
        Assert.True(n == 403 && !File.Exists(strConfig), $"foreign-origin JSON POST refused, got {n}");
        n = NPost("{\"a\":3}", "application/json", null, $"evil.example:{nPort}");
        Assert.True(n == 403 && !File.Exists(strConfig), $"foreign Host refused, got {n}");
        n = NPost("{\"a\":4}", "text/plain;charset=UTF-8", strOwn);
        Assert.True(n == 415 && !File.Exists(strConfig), $"non-JSON write refused, got {n}");
        n = NPost("{\"a\":5}", "application/json", strOwn, strMethod: "PUT");
        Assert.True(n == 405 && !File.Exists(strConfig), $"PUT refused, got {n}");
        n = NPost("{\"a\":6}", "application/json; charset=utf-8", strOwn);
        Assert.True(n == 200 && File.ReadAllText(strConfig) == "{\"a\":6}", $"own-origin JSON write accepted, got {n}");
    }

    /// <summary>A local program that sends the right Host, JSON and no Origin,
    /// but not the token, reaches no handler on any route (fix review S3), the
    /// field compile included (AUT-12). The page itself is served without it and
    /// does not contain it.</summary>
    public static void UiServerRefusesRequestsWithoutToken()
    {
        (string strBase, string strConfig, _) = UiServerStarted("ui-token");
        string strDir = Path.GetDirectoryName(Path.GetDirectoryName(strConfig)!)!;
        string strMarker = Path.Combine(strDir, "ran.txt");
        string strSpec = Path.Combine(strDir, "spec", "part.field.json");
        using var oClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        (int, string) NSend(string strMethod, string strPath, string? strBody, string? strToken)
        {
            var oReq = new HttpRequestMessage(new HttpMethod(strMethod), strBase + strPath);
            if (strBody is not null)
            {
                oReq.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(strBody));
                oReq.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
            }
            if (strToken is not null)
                oReq.Headers.TryAddWithoutValidation(ObcSlicerUi.Server.StrTokenHeader, strToken);
            HttpResponseMessage oResp = oClient.Send(oReq);
            return ((int)oResp.StatusCode, oResp.Content.ReadAsStringAsync().Result);
        }

        (int n, string strPage) = NSend("GET", "/", null, null);
        Assert.True(n == 200 && strPage.Contains("stand-in page") && !strPage.Contains(StrUiToken),
            $"the page is served without the token and does not carry it, got {n}");

        string strField = System.Text.Json.JsonSerializer.Serialize(new
        {
            spec_path = strSpec, outdir = Path.Combine(strDir, "out"), spec_text = "{}",
        });
        WithEnv(new() { ["OBCSLICE_FIELDENGINE"] = StrMarkerProgram(strDir, strMarker) }, () =>
        {
            foreach (string? strToken in new[] { null, "", "wrong-token", StrUiToken + "x" })
            {
                (n, string strJson) = NSend("POST", "/api/fieldcompile", strField, strToken);
                Assert.True(n == 401 && StrUiError(strJson).Contains(ObcSlicerUi.Server.StrTokenHeader),
                    $"field compile with token '{strToken}' refused with 401, got {n}: {strJson}");
                (n, _) = NSend("POST", "/api/config", "{\"a\":1}", strToken);
                Assert.True(n == 401, $"config write with token '{strToken}' refused, got {n}");
                (n, _) = NSend("GET", "/api/config", null, strToken);
                Assert.True(n == 401, $"config read with token '{strToken}' refused, got {n}");
                (n, _) = NSend("POST", "/api/no-such-route", "{}", strToken);
                Assert.True(n == 401, $"unknown route with token '{strToken}' refused before routing, got {n}");
            }
            Assert.True(!File.Exists(strMarker) && !File.Exists(strSpec) && !File.Exists(strConfig),
                "no request without the token started a program or wrote a file");

            (n, string strOk) = NSend("POST", "/api/fieldcompile", strField, StrUiToken);
            Assert.True(n == 200 && File.Exists(strMarker) && File.Exists(strSpec),
                $"with the token the operator's engine runs, got {n}: {strOk}");
        });
    }

    public static void MismatchedSidecarIsExitCode2()
    {
        string strDir = Directory.CreateTempSubdirectory("obcslice-e2e").FullName;
        string strModel = Path.Combine(strDir, "part.stl");
        File.WriteAllBytes(strModel, new byte[] { 1, 2, 3 });
        string strMach = Path.Combine(strDir, "mach.json");
        string strProc = Path.Combine(strDir, "proc.json");
        File.WriteAllText(strMach, "{}");
        File.WriteAllText(strProc, "{}");
        string strSidecar = Path.Combine(strDir, "part.provenance.json");
        File.WriteAllText(strSidecar,
            "{\"schema\":\"odc/provenance/0.1\",\"artifact\":{\"sha256\":\"" + new string('0', 64) + "\"}}");

        int nExit = ObcSlice.Program.Main(new[]
        {
            "slice", "--model", strModel, "--machine", strMach, "--process", strProc,
            "--outdir", Path.Combine(strDir, "out"), "--dry-run", "--design-sidecar", strSidecar,
        });
        Assert.True(nExit == 2, $"mismatch must exit 2, got {nExit}");
    }

    // ---- obc-material/0.1: Open Filament Database pin ------------------------

    private const string StrOfdFilament = """
        {"uuid":"u","id":"ce414bd4-ea08-58c5-97f0-0396d2aedb47","name":"PLA Basic",
         "diameter_tolerance":0.03,"density":1.24,
         "min_print_temperature":190,"max_print_temperature":230,
         "min_bed_temperature":35,"max_bed_temperature":45,"max_volumetric_speed":21,
         "min_fan_speed":100,"max_fan_speed":100,"dry_temperature":50,"dry_time":8,
         "data_sheet_url":"https://example.invalid/tds.pdf",
         "slicer_settings":{"orcaslicer":{"generic_id":"GFL99","id":"OGFA00","profile_name":"Bambu PLA Basic"}},
         "slug":"basic","material":"PLA","discontinued":false}
        """;

    private static (string StrFil, string StrMan) WriteOfdFixture(string strDir, string strFilament = StrOfdFilament,
        string? strSha = null)
    {
        string strFil = Path.Combine(strDir, "filament.json");
        File.WriteAllText(strFil, strFilament);
        byte[] ab = File.ReadAllBytes(strFil);
        string strHash = strSha ?? Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(ab)).ToLowerInvariant();
        string strMan = Path.Combine(strDir, "manifest.json");
        File.WriteAllText(strMan,
            "{\"dataset_version\":\"2026.11.04\",\"generated_at\":\"2026-11-04T02:16:41Z\",\"artifact_count\":1," +
            "\"artifacts\":[{\"path\":\"api/v1/brands/bambu_lab/materials/PLA/filaments/basic/index.json\"," +
            $"\"sha256\":\"{strHash}\",\"size\":{ab.Length}}}]}}");
        return (strFil, strMan);
    }

    public static void MaterialPinBuildsCanonicalRecordFromVerifiedBytes()
    {
        string strDir = Directory.CreateTempSubdirectory("obc-mat").FullName;
        var (strFil, strMan) = WriteOfdFixture(strDir);
        byte[] ab = MaterialPin.Build("bambu_lab", "PLA", "basic",
            File.ReadAllBytes(strFil), File.ReadAllBytes(strMan), new DateTime(2026, 11, 4, 12, 0, 0, DateTimeKind.Utc));
        string str = Encoding.ASCII.GetString(ab);
        Assert.True(str.StartsWith("{\"absent_in_source\":[", StringComparison.Ordinal), "canonical: sorted keys, no whitespace");
        Assert.True(str.Contains("\"density_g_cm3\":\"1.24\""), "density is the source's own text");
        Assert.True(str.Contains("\"max_print_temperature_c\":\"230\""), "temperature lifted with unit key");
        Assert.True(str.Contains("\"dataset_version\":\"2026.11.04\""), "dataset version pinned");
        Assert.True(str.Contains("\"not_in_source\":[\"shrinkage\""), "OFD is never cited for shrinkage");
        Assert.True(str.Contains("\"chamber_temperature_c\""), "absent optional fields are listed, not defaulted");
        Assert.True(str.Contains("\"orcaslicer\":{\"generic_id\":\"GFL99\",\"id\":\"OGFA00\""), "slicer profile ids carried");
        Assert.True(!str.Contains("1.24,") && !str.Contains(":1.24"), "no bare floats anywhere");
        // byte-stable: same inputs, same bytes
        byte[] ab2 = MaterialPin.Build("bambu_lab", "PLA", "basic",
            File.ReadAllBytes(strFil), File.ReadAllBytes(strMan), new DateTime(2026, 11, 4, 12, 0, 0, DateTimeKind.Utc));
        Assert.True(ab.AsSpan().SequenceEqual(ab2), "deterministic");
    }

    public static void MaterialPinRefusesManifestMismatchAndUnknownPath()
    {
        string strDir = Directory.CreateTempSubdirectory("obc-mat").FullName;
        var (strFil, strMan) = WriteOfdFixture(strDir, strSha: new string('0', 64));
        Assert.Throws<InvalidDataException>(() => MaterialPin.Build("bambu_lab", "PLA", "basic",
            File.ReadAllBytes(strFil), File.ReadAllBytes(strMan), DateTime.UtcNow), "hash mismatch refused");
        var (strFil2, strMan2) = WriteOfdFixture(strDir);
        Assert.Throws<InvalidDataException>(() => MaterialPin.Build("bambu_lab", "PLA", "galaxy",
            File.ReadAllBytes(strFil2), File.ReadAllBytes(strMan2), DateTime.UtcNow), "path not in manifest refused");
        Assert.Throws<InvalidDataException>(() => MaterialPin.Build("bambu_lab", "PETG", "basic",
            File.ReadAllBytes(strFil2), File.ReadAllBytes(strMan2), DateTime.UtcNow), "identity mismatch refused");
    }

    public static void MaterialPinRefusesMissingRequiredField()
    {
        string strDir = Directory.CreateTempSubdirectory("obc-mat").FullName;
        var (strFil, strMan) = WriteOfdFixture(strDir,
            "{\"id\":\"x\",\"name\":\"No density\",\"diameter_tolerance\":0.03,\"slug\":\"basic\",\"material\":\"PLA\"}");
        Assert.Throws<InvalidDataException>(() => MaterialPin.Build("bambu_lab", "PLA", "basic",
            File.ReadAllBytes(strFil), File.ReadAllBytes(strMan), DateTime.UtcNow), "density required by OFD schema");
    }

    public static void MaterialCliPinsFromFilesAndSummaryLoads()
    {
        string strDir = Directory.CreateTempSubdirectory("obc-mat").FullName;
        var (strFil, strMan) = WriteOfdFixture(strDir);
        string strOut = Path.Combine(strDir, "pla-basic.material.json");
        int nExit = ObcSlice.Program.Main(new[] { "material", "pin", "--brand", "bambu_lab", "--material", "PLA",
            "--filament", "basic", "--out", strOut, "--from-file", strFil, "--manifest-file", strMan });
        Assert.True(nExit == 0, $"pin exit 0, got {nExit}");
        MaterialPin.Summary oSum = MaterialPin.Load(strOut);
        Assert.Equal("PLA Basic", oSum.StrName);
        Assert.True(oSum.NMinNozzleC == 190 && oSum.NMaxNozzleC == 230, "range read back");
        Assert.True(ObcSlice.Program.Main(new[] { "material", "pin", "--brand", "bambu_lab" }) == 2, "missing flags exit 2");
    }

    public static void MaterialLoadReadsWholeDecimalTemperaturesAndRefusesFractions()
    {
        string strDir = Directory.CreateTempSubdirectory("obc-mat").FullName;
        string Pin(string strMax)
        {
            var (strFil, strMan) = WriteOfdFixture(strDir,
                StrOfdFilament.Replace("\"max_print_temperature\":230", "\"max_print_temperature\":" + strMax));
            string strOut = Path.Combine(strDir, $"m{strMax}.material.json");
            File.WriteAllBytes(strOut, MaterialPin.Build("bambu_lab", "PLA", "basic",
                File.ReadAllBytes(strFil), File.ReadAllBytes(strMan), DateTime.UtcNow));
            return strOut;
        }
        Assert.True(MaterialPin.Load(Pin("230.0")).NMaxNozzleC == 230, "230.0 reads as 230");
        Assert.True(MaterialPin.Load(Pin("2.3e2")).NMaxNozzleC == 230, "2.3e2 reads as 230");
        Assert.Throws<InvalidDataException>(() => MaterialPin.Load(Pin("215.5")), "215.5 is not a whole degree");
    }

    public static void MaterialPinRefusesQueryFragmentAndBackslashSegments()
    {
        foreach (string strBad in new[] { "basic?x=1", "basic#frag", "a\\b", "a/b", "..", "" })
            Assert.Throws<ArgumentException>(() => MaterialPin.ValidateSegments("bambu_lab", "PLA", strBad), strBad);
        MaterialPin.ValidateSegments("bambu_lab", "PLA", "basic");
        string strDir = Directory.CreateTempSubdirectory("obc-mat").FullName;
        var (strFil, strMan) = WriteOfdFixture(strDir);
        Assert.True(ObcSlice.Program.Main(new[] { "material", "pin", "--brand", "bambu_lab", "--material", "PLA",
            "--filament", "basic?x", "--out", Path.Combine(strDir, "o.json"),
            "--from-file", strFil, "--manifest-file", strMan }) == 2, "'?' in a segment exits 2");
        byte[] abMan = File.ReadAllBytes(strMan);
        Assert.True(MaterialPin.BInManifest(abMan, MaterialPin.StrManifestPath("bambu_lab", "PLA", "basic")), "listed");
        Assert.True(!MaterialPin.BInManifest(abMan, MaterialPin.StrManifestPath("bambu_lab", "PLA", "galaxy")), "not listed");
        Assert.Throws<InvalidDataException>(() => MaterialPin.BInManifest(Encoding.ASCII.GetBytes("{"), "x"), "bad JSON");
    }

    public static void Obc3mfRefusesNonStringMaterialAndOverride()
    {
        string strDir = Directory.CreateTempSubdirectory("obc3mf-mat").FullName;
        WriteTetraStl(Path.Combine(strDir, "body.stl"));
        string strManifest = Path.Combine(strDir, "m.json");
        string StrManifest(string strPartExtra) => """
            { "output": "part.3mf",
              "printer": { "nozzle_diameter_mm": "0.4", "printable_width_mm": 350,
                           "printable_depth_mm": 350, "printable_height_mm": 350 },
              "parts": [ { "mesh": "body.stl", "name": "body", "filament": 1, EXTRA } ] }
            """.Replace("EXTRA", strPartExtra);
        File.WriteAllText(strManifest, StrManifest("\"material\": 7"));
        Assert.True(Obc3mf.Program.Main(new[] { "compile", "--manifest", strManifest }) == 2, "numeric material exits 2");
        File.WriteAllText(strManifest, StrManifest("\"overrides\": { \"nozzle_temperature\": 220 }"));
        Assert.True(Obc3mf.Program.Main(new[] { "compile", "--manifest", strManifest }) == 2, "numeric override exits 2");
    }

    public static void Obc3mfChecksNozzleTemperatureAgainstPinnedMaterial()
    {
        string strDir = Directory.CreateTempSubdirectory("obc3mf-mat").FullName;
        WriteTetraStl(Path.Combine(strDir, "body.stl"));
        var (strFil, strMan) = WriteOfdFixture(strDir);
        string strMat = Path.Combine(strDir, "pla.material.json");
        Assert.True(ObcSlice.Program.Main(new[] { "material", "pin", "--brand", "bambu_lab", "--material", "PLA",
            "--filament", "basic", "--out", strMat, "--from-file", strFil, "--manifest-file", strMan }) == 0, "pin");

        string strManifest = Path.Combine(strDir, "m.json");
        string StrManifest(string strTemp) => """
            { "output": "part.3mf",
              "printer": { "nozzle_diameter_mm": "0.4", "printable_width_mm": 350,
                           "printable_depth_mm": 350, "printable_height_mm": 350 },
              "parts": [ { "mesh": "body.stl", "name": "body", "filament": 1, "material": "pla.material.json",
                           "overrides": { "nozzle_temperature": "TEMP" } } ] }
            """.Replace("TEMP", strTemp);

        File.WriteAllText(strManifest, StrManifest("260"));
        Assert.True(Obc3mf.Program.Main(new[] { "compile", "--manifest", strManifest }) == 2,
            "260 C is outside PLA Basic's 190-230: refused");

        File.WriteAllText(strManifest, StrManifest("220"));
        Assert.True(Obc3mf.Program.Main(new[] { "compile", "--manifest", strManifest }) == 0, "220 C accepted");
        string strRecord = File.ReadAllText(Path.Combine(strDir, "part.3mf.project.json"));
        Assert.True(strRecord.Contains("\"filament_name\":\"PLA Basic\""), "material identity in compile record");
        Assert.True(strRecord.Contains("\"dataset_version\":\"2026.11.04\""), "dataset version in compile record");
        Assert.True(strRecord.Contains("\"record_sha256\":\""), "material record hash in compile record");
    }
}
