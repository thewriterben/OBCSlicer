using System.Text.Json;

namespace ObcSlice;

/// <summary>What the check does with a parameter's value.</summary>
public enum GcodeParamKind
{
    /// <summary>A coordinate on that axis; only on a command whose role is Move.</summary>
    X, Y, Z,
    /// <summary>Must be a plain decimal number; its value is not checked.</summary>
    Number,
    /// <summary>Traditional commands only: a letter alone or with a number (`G28 X`).</summary>
    Flag,
    /// <summary>Extended commands only: any value the syntax accepts; not checked.</summary>
    Text,
    /// <summary>A nozzle target in degrees C; required, and checked against the limit.</summary>
    NozzleTemperature,
    /// <summary>A bed target in degrees C; required, and checked against the limit.</summary>
    BedTemperature,
}

/// <summary>What a command does to the state the check tracks.</summary>
public enum GcodeRole
{
    /// <summary>Changes neither position nor positioning mode.</summary>
    Passive,
    /// <summary>A straight move to the coordinates it names.</summary>
    Move,
    /// <summary>Coordinates are absolute from here on.</summary>
    Absolute,
    /// <summary>Coordinates are relative from here on.</summary>
    Relative,
    /// <summary>Homes the axes it names (all, when it names none): their position is
    /// then the printer's to know, not the file's.</summary>
    Home,
    /// <summary>A macro or any command whose body is on the printer: afterwards
    /// neither the position nor the positioning mode is known.</summary>
    Opaque,
}

public sealed record GcodeCommandSpec(
    string StrName, GcodeRole ERole, IReadOnlyDictionary<string, GcodeParamKind> OParams, string StrDialectId);

/// <summary>
/// `obc-gcode-dialect/0.1`: the list of commands a G-code file may contain, with the
/// parameters each may carry. The check refuses every command and every parameter
/// that no loaded dialect declares, so the list is an allowlist and a file with a
/// typing mistake in it fails closed. See docs/specs/GCODE-CHECK.md.
/// </summary>
public sealed class GcodeDialect
{
    public const string StrSchema = "obc-gcode-dialect/0.1";

    /// <summary>Commands that write to the printer's persistent settings. No dialect
    /// may declare them, and the check names them before it looks at any dialect.
    /// M500: Marlin, "Save all configurable settings to EEPROM."
    /// (https://marlinfw.org/docs/gcode/M500.html). SAVE_CONFIG: Klipper, "This
    /// command will overwrite the main printer config file and restart the host
    /// software." (https://www.klipper3d.org/G-Codes.html, section configfile).
    /// Both read 2026-12-13.</summary>
    public static readonly IReadOnlySet<string> AstrPersistentWrites =
        new HashSet<string>(StringComparer.Ordinal) { "M500", "SAVE_CONFIG" };

    public sealed record Source(string StrId, string StrFileName, string StrSha256);

    public IReadOnlyList<Source> ASources { get; }
    public IReadOnlyDictionary<string, GcodeCommandSpec> OCommands { get; }

    private GcodeDialect(List<Source> aSources, Dictionary<string, GcodeCommandSpec> oCommands)
    {
        ASources = aSources;
        OCommands = oCommands;
    }

    /// <summary>Loads one or more dialect files as one allowlist. A command declared
    /// by two files is refused: which declaration wins must never depend on order.</summary>
    public static GcodeDialect Load(IReadOnlyList<string> astrPaths)
    {
        if (astrPaths.Count == 0)
            throw new ArgumentException("at least one dialect file is required.");
        List<Source> aSources = new();
        Dictionary<string, GcodeCommandSpec> oCommands = new(StringComparer.Ordinal);
        foreach (string strPath in astrPaths)
        {
            string strFile = Path.GetFileName(strPath);
            byte[] ab = GcodeRecords.AbRead(strPath);
            using JsonDocument oDoc = GcodeRecords.Parse(ab, strFile);
            JsonElement oRoot = oDoc.RootElement;
            if (oRoot.ValueKind != JsonValueKind.Object
                || !oRoot.TryGetProperty("record", out JsonElement oRecord)
                || oRecord.ValueKind != JsonValueKind.String || oRecord.GetString() != StrSchema)
                throw new InvalidDataException($"{strFile}: not an {StrSchema} record.");
            string strId = oRoot.TryGetProperty("id", out JsonElement oId) && oId.ValueKind == JsonValueKind.String
                ? oId.GetString()! : "";
            if (!GcodeRecords.BIsSafeId(strId))
                throw new InvalidDataException($"{strFile}: \"id\" must be 1 to 64 of a-z, 0-9, '-', '_', '.', '/'.");
            if (aSources.Any(o => o.StrId == strId))
                throw new InvalidDataException($"{strFile}: dialect id \"{strId}\" is loaded twice.");
            if (!oRoot.TryGetProperty("commands", out JsonElement oCmds) || oCmds.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"{strFile}: \"commands\" must be an object.");

            foreach (JsonProperty oCmd in oCmds.EnumerateObject())
            {
                string strName = oCmd.Name;
                bool bTraditional = GcodeSyntax.BIsTraditionalName(strName);
                if (!bTraditional && !GcodeSyntax.BIsExtendedName(strName))
                    throw new InvalidDataException(
                        $"{strFile}: a command name is not upper-case letters followed by digits.");
                if (AstrPersistentWrites.Contains(strName))
                    throw new InvalidDataException(
                        $"{strFile}: {strName} writes the printer's persistent settings; no dialect may declare it.");
                if (oCommands.ContainsKey(strName))
                    throw new InvalidDataException($"{strFile}: {strName} is declared twice across the dialect files.");
                if (oCmd.Value.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException($"{strFile}: {strName} must be an object.");

                GcodeRole eRole = GcodeRole.Passive;
                Dictionary<string, GcodeParamKind> oParams = new(StringComparer.Ordinal);
                foreach (JsonProperty oField in oCmd.Value.EnumerateObject())
                {
                    switch (oField.Name)
                    {
                        case "role":
                            eRole = ERoleFrom(oField.Value, strFile, strName);
                            break;
                        case "params":
                            if (oField.Value.ValueKind != JsonValueKind.Object)
                                throw new InvalidDataException($"{strFile}: {strName}.params must be an object.");
                            foreach (JsonProperty oParam in oField.Value.EnumerateObject())
                            {
                                bool bNameOk = bTraditional
                                    ? oParam.Name.Length == 1 && oParam.Name[0] is >= 'A' and <= 'Z'
                                    : GcodeSyntax.BIsExtendedParamName(oParam.Name);
                                if (!bNameOk)
                                    throw new InvalidDataException(
                                        $"{strFile}: {strName} declares a parameter name its syntax cannot carry.");
                                if (!oParams.TryAdd(oParam.Name, EKindFrom(oParam.Value, strFile, strName, oParam.Name)))
                                    throw new InvalidDataException(
                                        $"{strFile}: {strName} declares parameter {oParam.Name} twice.");
                            }
                            break;
                        case "source" or "note":
                            if (oField.Value.ValueKind != JsonValueKind.String)
                                throw new InvalidDataException($"{strFile}: {strName}.{oField.Name} must be a string.");
                            break;
                        default:
                            throw new InvalidDataException(
                                $"{strFile}: {strName} has a field that is not role, params, source or note.");
                    }
                }
                foreach ((string strParam, GcodeParamKind eKind) in oParams)
                {
                    if (eKind is GcodeParamKind.X or GcodeParamKind.Y or GcodeParamKind.Z && eRole != GcodeRole.Move)
                        throw new InvalidDataException(
                            $"{strFile}: {strName}.{strParam} is a coordinate, but the command's role is not \"move\".");
                    if (eKind == GcodeParamKind.Flag && !bTraditional)
                        throw new InvalidDataException($"{strFile}: {strName}.{strParam}: \"flag\" is for traditional commands.");
                    if (eKind == GcodeParamKind.Text && bTraditional)
                        throw new InvalidDataException($"{strFile}: {strName}.{strParam}: \"text\" is for extended commands.");
                }
                if (eRole is GcodeRole.Move or GcodeRole.Home && !bTraditional)
                    throw new InvalidDataException(
                        $"{strFile}: {strName}: only a traditional command can have the role \"move\" or \"home\".");
                oCommands[strName] = new GcodeCommandSpec(strName, eRole, oParams, strId);
            }
            aSources.Add(new Source(strId, strFile, GcodeRecords.StrSha256(ab)));
        }
        return new GcodeDialect(aSources, oCommands);
    }

    private static GcodeRole ERoleFrom(JsonElement o, string strFile, string strName)
        => (o.ValueKind == JsonValueKind.String ? o.GetString() : null) switch
        {
            "passive" => GcodeRole.Passive,
            "move" => GcodeRole.Move,
            "absolute" => GcodeRole.Absolute,
            "relative" => GcodeRole.Relative,
            "home" => GcodeRole.Home,
            "opaque" => GcodeRole.Opaque,
            _ => throw new InvalidDataException(
                $"{strFile}: {strName}.role must be passive, move, absolute, relative, home or opaque."),
        };

    private static GcodeParamKind EKindFrom(JsonElement o, string strFile, string strName, string strParam)
        => (o.ValueKind == JsonValueKind.String ? o.GetString() : null) switch
        {
            "x" => GcodeParamKind.X,
            "y" => GcodeParamKind.Y,
            "z" => GcodeParamKind.Z,
            "number" => GcodeParamKind.Number,
            "flag" => GcodeParamKind.Flag,
            "text" => GcodeParamKind.Text,
            "nozzle_temperature" => GcodeParamKind.NozzleTemperature,
            "bed_temperature" => GcodeParamKind.BedTemperature,
            _ => throw new InvalidDataException(
                $"{strFile}: {strName}.{strParam} must be x, y, z, number, flag, text, nozzle_temperature or bed_temperature."),
        };
}
