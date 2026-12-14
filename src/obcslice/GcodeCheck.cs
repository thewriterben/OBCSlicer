using System.Security.Cryptography;
using System.Text;

namespace ObcSlice;

public sealed record GcodeFinding(int NLine, string StrKind, string? StrCommand, string StrDetail);

/// <summary>
/// The G-code check: reads a G-code file itself, line by line, and refuses it unless
/// every command is one a dialect declares, every temperature target is within the
/// material's and the machine's limits, and every move stays inside the machine's
/// envelope. What it cannot establish it refuses. See docs/specs/GCODE-CHECK.md.
/// </summary>
public static class GcodeCheck
{
    public const string StrSchema = "obc-gcode-check/0.1";
    public const int NMaxFindingsKept = 100;
    private const int NMaxLineBytes = 1 << 20;

    /// <summary>What the check does not look at. Written into every record, so an
    /// accepted file is never read as more than it is.</summary>
    public static readonly string[] AstrNotChecked =
    [
        "what a macro or any other command with the role \"opaque\" does on the printer; only the parameters the file passes to it are checked",
        "where the machine's envelope starts; each axis is taken to run from 0 to the size the machine record states",
        "feed rates, accelerations and extrusion amounts",
        "a lower temperature limit; only targets above the maximum, or below 0, are refused",
        "the chamber; no command for it is declared, so a file that sets one is refused as an unknown command",
        "whether the file was made by the slicer, the profile or the design it claims; this record holds the file's sha256 and nothing about its origin",
    ];

    public sealed record Result(
        string StrGcodeSha256, long NBytes, int NLines, int NCommands, int NMoves,
        IReadOnlyList<GcodeFinding> AFindings, int NFindingCount)
    {
        public bool BAccepted => NFindingCount == 0;
    }

    /// <summary>Checks one G-code stream, hashing the bytes it reads as it reads
    /// them. Lines end at '\n', as they do for Klipper's virtual_sdcard.</summary>
    public static Result Run(Stream oGcode, GcodeDialect oDialect, GcodeLimits oLimits)
    {
        State oState = new(oDialect, oLimits);
        using IncrementalHash oHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] abChunk = new byte[1 << 16];
        MemoryStream oLine = new();
        bool bTooLong = false;
        long nBytes = 0;
        int nRead;
        while ((nRead = oGcode.Read(abChunk, 0, abChunk.Length)) > 0)
        {
            oHash.AppendData(abChunk, 0, nRead);
            nBytes += nRead;
            for (int i = 0; i < nRead; i++)
            {
                if (abChunk[i] == (byte)'\n')
                {
                    oState.Line(bTooLong ? null : Encoding.Latin1.GetString(oLine.GetBuffer(), 0, (int)oLine.Length));
                    oLine.SetLength(0);
                    bTooLong = false;
                }
                else if (oLine.Length >= NMaxLineBytes)
                    bTooLong = true;
                else
                    oLine.WriteByte(abChunk[i]);
            }
        }
        if (oLine.Length > 0 || bTooLong)
            oState.Line(bTooLong ? null : Encoding.Latin1.GetString(oLine.GetBuffer(), 0, (int)oLine.Length));
        return new Result(
            Convert.ToHexString(oHash.GetHashAndReset()).ToLowerInvariant(), nBytes,
            oState.NLine, oState.NCommands, oState.NMoves, oState.AFindings, oState.NFindingCount);
    }

    private sealed class State(GcodeDialect oDialect, GcodeLimits oLimits)
    {
        public int NLine, NCommands, NMoves, NFindingCount;
        public readonly List<GcodeFinding> AFindings = new();

        // Null means "not known from the file": the positioning mode before the first
        // G90 or G91 and after an opaque command; an axis before the first absolute
        // move that names it, after a home, and after an opaque command.
        private bool? m_bAbsolute;
        private readonly decimal?[] m_adPos = new decimal?[3];
        private static readonly string[] s_astrAxis = ["X", "Y", "Z"];

        private void Add(string strKind, string? strCommand, string strDetail)
        {
            NFindingCount++;
            if (AFindings.Count < NMaxFindingsKept)
                AFindings.Add(new GcodeFinding(NLine, strKind, strCommand, strDetail));
        }

        public void Line(string? strRaw)
        {
            NLine++;
            if (strRaw is null)
            {
                Add("unreadable_line", null, $"a line of more than {NMaxLineBytes} bytes");
                return;
            }
            GcodeLine? oLine = GcodeSyntax.Parse(strRaw, out string? strKind, out string? strError);
            if (oLine is null)
            {
                if (strKind is not null)
                    Add(strKind, null, strError!);
                return;
            }
            NCommands++;
            string strName = oLine.StrName;
            if (GcodeDialect.AstrPersistentWrites.Contains(strName))
            {
                Add("persistent_write", strName, $"{strName} writes the printer's persistent settings");
                return;
            }
            if (!oDialect.OCommands.TryGetValue(strName, out GcodeCommandSpec? oSpec))
            {
                Add("unknown_command", strName, $"no loaded dialect declares {strName}");
                return;
            }

            int nBefore = NFindingCount;
            Dictionary<string, decimal> oNumbers = new(StringComparer.Ordinal);
            foreach ((string strKey, string strValue) in oLine.AParams)
            {
                if (!oSpec.OParams.TryGetValue(strKey, out GcodeParamKind eKind))
                {
                    Add("undeclared_parameter", strName, $"{strName} is not declared with a parameter {strKey}");
                    continue;
                }
                if (eKind is GcodeParamKind.Flag or GcodeParamKind.Text)
                    continue;
                if (!GcodeSyntax.BTryNumber(strValue, out decimal dValue))
                {
                    Add("bad_number", strName, $"parameter {strKey} of {strName} needs a plain decimal number");
                    continue;
                }
                oNumbers[strKey] = dValue;
                if (eKind == GcodeParamKind.NozzleTemperature)
                    Temperature("nozzle", strName, strKey, dValue, oLimits.DNozzleMaxC, oLimits.StrNozzleFrom);
                else if (eKind == GcodeParamKind.BedTemperature)
                    Temperature("bed", strName, strKey, dValue, oLimits.DBedMaxC, oLimits.StrBedFrom);
            }
            foreach ((string strKey, GcodeParamKind eKind) in oSpec.OParams)
            {
                if (eKind is GcodeParamKind.NozzleTemperature or GcodeParamKind.BedTemperature
                    && !oLine.AParams.Any(o => o.Key == strKey))
                    Add("missing_parameter", strName,
                        $"{strName} is given without its temperature parameter {strKey}, so the target is the printer's to choose");
            }

            // A line with a finding changes nothing: the verdict is already "refused",
            // and what is reported after it is best effort.
            if (NFindingCount != nBefore)
                return;
            switch (oSpec.ERole)
            {
                case GcodeRole.Absolute: m_bAbsolute = true; break;
                case GcodeRole.Relative: m_bAbsolute = false; break;
                case GcodeRole.Opaque:
                    m_bAbsolute = null;
                    Array.Clear(m_adPos);
                    break;
                case GcodeRole.Home:
                    bool bNamed = oLine.AParams.Any(o => Array.IndexOf(s_astrAxis, o.Key) >= 0);
                    for (int i = 0; i < 3; i++)
                        if (!bNamed || oLine.AParams.Any(o => o.Key == s_astrAxis[i])) m_adPos[i] = null;
                    break;
                case GcodeRole.Move:
                    Move(oSpec, oNumbers);
                    break;
            }
        }

        private void Temperature(
            string strWhat, string strName, string strKey, decimal dValue, decimal? dMax, string strFrom)
        {
            string strKind = $"{strWhat}_temperature_out_of_range";
            if (dValue < 0)
                Add(strKind, strName, $"{strName} {strKey} {GcodeSyntax.StrNumber(dValue)} is below 0");
            else if (dMax is null && dValue != 0)
                Add($"{strWhat}_temperature_no_limit", strName,
                    $"{strName} sets a {strWhat} temperature, and neither the material nor the machine record states a maximum for it");
            else if (dMax is decimal d && dValue > d)
                Add(strKind, strName,
                    $"{strName} {strKey} {GcodeSyntax.StrNumber(dValue)} is above {GcodeSyntax.StrNumber(d)}, the {strFrom} record's maximum");
        }

        private void Move(GcodeCommandSpec oSpec, Dictionary<string, decimal> oNumbers)
        {
            NMoves++;
            decimal[] adMax = [oLimits.DXMaxMm, oLimits.DYMaxMm, oLimits.DZMaxMm];
            decimal?[] adNext = (decimal?[])m_adPos.Clone();
            int nBefore = NFindingCount;
            foreach ((string strKey, decimal dValue) in oNumbers)
            {
                int nAxis = oSpec.OParams[strKey] switch
                {
                    GcodeParamKind.X => 0,
                    GcodeParamKind.Y => 1,
                    GcodeParamKind.Z => 2,
                    _ => -1,
                };
                if (nAxis < 0)
                    continue;
                string strAxis = s_astrAxis[nAxis];
                if (m_bAbsolute is null)
                {
                    Add("positioning_mode_unknown", oSpec.StrName,
                        $"{oSpec.StrName} moves {strAxis} before the file has said whether coordinates are absolute or relative");
                    return;
                }
                decimal dTarget;
                if (m_bAbsolute.Value)
                    dTarget = dValue;
                else if (m_adPos[nAxis] is decimal dFrom)
                {
                    try { dTarget = dFrom + dValue; }
                    catch (OverflowException) { dTarget = decimal.MaxValue; }
                }
                else
                {
                    Add("position_unknown", oSpec.StrName,
                        $"{oSpec.StrName} moves {strAxis} by a relative amount from a position the file has not set");
                    continue;
                }
                if (dTarget < 0 || dTarget > adMax[nAxis])
                    Add("move_outside_envelope", oSpec.StrName,
                        $"{oSpec.StrName} takes {strAxis} to {GcodeSyntax.StrNumber(dTarget)}, outside 0 to {GcodeSyntax.StrNumber(adMax[nAxis])}");
                else
                    adNext[nAxis] = dTarget;
            }
            if (NFindingCount == nBefore)
                adNext.CopyTo(m_adPos, 0);
        }
    }

    /// <summary>The canonical `obc-gcode-check/0.1` record. It holds no time and no
    /// path, so the same inputs give the same bytes.</summary>
    public static byte[] BuildRecord(
        string strGcodeName, Result oResult, GcodeRecords.Machine oMachine, GcodeRecords.Material oMaterial,
        GcodeDialect oDialect, GcodeLimits oLimits)
    {
        static Dictionary<string, object?> ORange(decimal dMax) => new()
        {
            ["min"] = "0",
            ["max"] = GcodeSyntax.StrNumber(dMax),
        };
        Dictionary<string, object?> oRecord = new()
        {
            ["record"] = StrSchema,
            ["verdict"] = oResult.BAccepted ? "accepted" : "refused",
            ["gcode"] = new Dictionary<string, object?>
            {
                ["name"] = strGcodeName,
                ["sha256"] = oResult.StrGcodeSha256,
                ["bytes"] = oResult.NBytes,
                ["lines"] = oResult.NLines,
                ["commands"] = oResult.NCommands,
                ["moves"] = oResult.NMoves,
            },
            ["machine"] = new Dictionary<string, object?>
            {
                ["machine_id"] = oMachine.StrMachineId,
                ["file_name"] = oMachine.StrFileName,
                ["file_sha256"] = oMachine.StrFileSha256,
            },
            ["material"] = new Dictionary<string, object?>
            {
                ["id"] = oMaterial.StrId,
                ["file_name"] = oMaterial.StrFileName,
                ["file_sha256"] = oMaterial.StrFileSha256,
            },
            ["dialects"] = oDialect.ASources.Select(o => (object?)new Dictionary<string, object?>
            {
                ["id"] = o.StrId,
                ["file_name"] = o.StrFileName,
                ["file_sha256"] = o.StrSha256,
            }).ToList(),
            ["limits"] = new Dictionary<string, object?>
            {
                ["x_mm"] = ORange(oLimits.DXMaxMm),
                ["y_mm"] = ORange(oLimits.DYMaxMm),
                ["z_mm"] = ORange(oLimits.DZMaxMm),
                ["nozzle_c"] = new Dictionary<string, object?>
                {
                    ["max"] = GcodeSyntax.StrNumber(oLimits.DNozzleMaxC),
                    ["from"] = oLimits.StrNozzleFrom,
                },
                ["bed_c"] = new Dictionary<string, object?>
                {
                    ["max"] = oLimits.DBedMaxC is decimal dBed ? GcodeSyntax.StrNumber(dBed) : null,
                    ["from"] = oLimits.StrBedFrom,
                },
            },
            ["findings"] = oResult.AFindings.Select(o => (object?)new Dictionary<string, object?>
            {
                ["line"] = o.NLine,
                ["kind"] = o.StrKind,
                ["command"] = o.StrCommand,
                ["detail"] = o.StrDetail,
            }).ToList(),
            ["finding_count"] = oResult.NFindingCount,
            ["findings_truncated"] = oResult.NFindingCount > oResult.AFindings.Count,
            ["not_checked"] = AstrNotChecked.Select(s => (object?)s).ToList(),
            ["tool"] = new Dictionary<string, object?> { ["name"] = "obcslice", ["version"] = "0.1.0" },
        };
        return CanonicalJson.Serialize(oRecord);
    }
}
