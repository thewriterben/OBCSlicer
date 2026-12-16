using System.Security.Cryptography;
using System.Text.Json;

namespace ObcSlice;

/// <summary>The limits a G-code file is held to, and where each came from.
/// A null bed limit means neither record states one.</summary>
public sealed record GcodeLimits(
    decimal DXMaxMm, decimal DYMaxMm, decimal DZMaxMm,
    decimal DNozzleMaxC, string StrNozzleFrom,
    decimal? DBedMaxC, string StrBedFrom);

/// <summary>
/// Reads the two registry records the G-code check takes its limits from: a machine
/// in OpenBuildCore's `machines.json` (machine record, schema_version 0 or 1; the
/// machine's own version, not the file's) and a material record of OpenPartsCore
/// (schema_version 0). Each file is read once; the bytes that were parsed are the
/// bytes that are hashed.
/// </summary>
public static class GcodeRecords
{
    public sealed record Machine(
        string StrMachineId, string StrFileName, string StrFileSha256,
        decimal DXMm, decimal DYMm, decimal DZMm, decimal? DMaxNozzleC, decimal? DMaxBedC);

    public sealed record Material(
        string StrId, string StrFileName, string StrFileSha256, decimal DNozzleMaxC, decimal? DBedMaxC);

    public static byte[] AbRead(string strPath)
    {
        if (!File.Exists(strPath))
            throw new FileNotFoundException($"not found: {strPath}");
        return File.ReadAllBytes(strPath);
    }

    public static string StrSha256(byte[] ab)
        => Convert.ToHexString(SHA256.HashData(ab)).ToLowerInvariant();

    public static JsonDocument Parse(byte[] ab, string strFile)
    {
        try { return JsonDocument.Parse(ab); }
        catch (JsonException) { throw new InvalidDataException($"{strFile}: not valid JSON."); }
    }

    /// <summary>An identifier safe to print and to put in a record: 1 to 64 of
    /// a-z, 0-9, '-', '_', '.', '/'.</summary>
    public static bool BIsSafeId(string str)
    {
        if (str.Length is 0 or > 64)
            return false;
        foreach (char c in str)
            if (!(c is >= 'a' and <= 'z' || char.IsAsciiDigit(c) || c is '-' or '_' or '.' or '/')) return false;
        return true;
    }

    public static Machine LoadMachine(string strPath, string strMachineId)
    {
        if (!BIsSafeId(strMachineId))
            throw new ArgumentException("--machine-id must be 1 to 64 of a-z, 0-9, '-', '_', '.', '/'.");
        string strFile = Path.GetFileName(strPath);
        byte[] ab = AbRead(strPath);
        using JsonDocument oDoc = Parse(ab, strFile);
        if (oDoc.RootElement.ValueKind != JsonValueKind.Object
            || !oDoc.RootElement.TryGetProperty("machines", out JsonElement oList)
            || oList.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"{strFile}: no \"machines\" list (OpenBuildCore machines.json).");

        JsonElement? oFound = null;
        foreach (JsonElement o in oList.EnumerateArray())
        {
            if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty("machine_id", out JsonElement oId)
                || oId.ValueKind != JsonValueKind.String || oId.GetString() != strMachineId)
                continue;
            if (oFound is not null)
                throw new InvalidDataException($"{strFile}: machine \"{strMachineId}\" is listed twice.");
            oFound = o;
        }
        if (oFound is not JsonElement oMachine)
            throw new InvalidDataException($"{strFile}: no machine \"{strMachineId}\".");
        // The machine's own version picks the rules it is read by (OpenBuildCore
        // ADR-0011). The four fields read here have the same names and places in both.
        bool bVersionOne = StrRequireVersion(oMachine, $"{strFile}: machine \"{strMachineId}\"", "0", "1") == "1";

        if (!oMachine.TryGetProperty("envelope_mm", out JsonElement oEnv) || oEnv.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"{strFile}: machine \"{strMachineId}\" has no envelope_mm.");
        decimal DAxis(string strAxis)
        {
            decimal? d = DOptional(oEnv, strAxis, $"{strFile}: envelope_mm.{strAxis}", bNullIsNotStated: false);
            if (d is not > 0)
                throw new InvalidDataException($"{strFile}: envelope_mm.{strAxis} must be a number above 0.");
            return d.Value;
        }
        decimal? dMaxNozzle = null, dMaxBed = null;
        if (oMachine.TryGetProperty("constraints", out JsonElement oCon) && oCon.ValueKind == JsonValueKind.Object)
        {
            // Version 1 writes every limit out, null where none is known. Version 0
            // leaves an unknown limit out, and a null there is refused as before.
            dMaxNozzle = DOptional(oCon, "max_nozzle_temp_c", $"{strFile}: constraints.max_nozzle_temp_c", bVersionOne);
            dMaxBed = DOptional(oCon, "max_bed_temp_c", $"{strFile}: constraints.max_bed_temp_c", bVersionOne);
        }
        return new Machine(strMachineId, strFile, StrSha256(ab), DAxis("x"), DAxis("y"), DAxis("z"), dMaxNozzle, dMaxBed);
    }

    public static Material LoadMaterial(string strPath)
    {
        string strFile = Path.GetFileName(strPath);
        byte[] ab = AbRead(strPath);
        using JsonDocument oDoc = Parse(ab, strFile);
        JsonElement oRoot = oDoc.RootElement;
        if (oRoot.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"{strFile}: not a JSON object.");
        StrRequireVersion(oRoot, strFile, "0");
        string strId = oRoot.TryGetProperty("id", out JsonElement oId) && oId.ValueKind == JsonValueKind.String
            ? oId.GetString()! : "";
        if (!strId.StartsWith("material/", StringComparison.Ordinal) || !BIsSafeId(strId))
            throw new InvalidDataException($"{strFile}: \"id\" is not a material id (OpenPartsCore material record).");
        if (!oRoot.TryGetProperty("attributes", out JsonElement oAttr) || oAttr.ValueKind != JsonValueKind.Object
            || !oAttr.TryGetProperty("normalised", out JsonElement oNorm) || oNorm.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"{strFile}: no attributes.normalised.");

        decimal? DMax(string strKey)
        {
            if (!oNorm.TryGetProperty(strKey, out JsonElement oRange))
                return null;
            if (oRange.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"{strFile}: attributes.normalised.{strKey} must be an object.");
            return DOptional(oRange, "max", $"{strFile}: attributes.normalised.{strKey}.max", bNullIsNotStated: false);
        }
        decimal? dNozzle = DMax("nozzle_temp_c");
        if (dNozzle is null)
            throw new InvalidDataException(
                $"{strFile}: the record states no maximum nozzle temperature (attributes.normalised.nozzle_temp_c.max), " +
                "so there is no limit to hold a file to.");
        return new Material(strId, strFile, StrSha256(ab), dNozzle.Value, DMax("bed_temp_c"));
    }

    /// <summary>The nozzle limit is the material's maximum, or the machine's when that
    /// is lower. The bed limit is the lower of the two that are stated, or none.</summary>
    public static GcodeLimits Limits(Machine oMachine, Material oMaterial)
    {
        bool bMachineNozzle = oMachine.DMaxNozzleC is decimal dMn && dMn < oMaterial.DNozzleMaxC;
        decimal? dBed = oMaterial.DBedMaxC;
        string strBedFrom = dBed is null ? "none" : "material";
        if (oMachine.DMaxBedC is decimal dMb && (dBed is null || dMb < dBed))
        {
            dBed = dMb;
            strBedFrom = "machine";
        }
        return new GcodeLimits(
            oMachine.DXMm, oMachine.DYMm, oMachine.DZMm,
            bMachineNozzle ? oMachine.DMaxNozzleC!.Value : oMaterial.DNozzleMaxC,
            bMachineNozzle ? "machine" : "material",
            dBed, strBedFrom);
    }

    /// <summary>The record's schema_version, which must be one of the versions named,
    /// written as that integer and nothing else (not 1.0, not "1"). A record of any
    /// other version, or of none, is refused: it is not read on a guess.</summary>
    private static string StrRequireVersion(JsonElement o, string strWhat, params string[] astrVersions)
    {
        if (o.TryGetProperty("schema_version", out JsonElement oV) && oV.ValueKind == JsonValueKind.Number
            && Array.IndexOf(astrVersions, oV.GetRawText()) >= 0)
            return oV.GetRawText();
        throw new InvalidDataException(astrVersions.Length == 1
            ? $"{strWhat}: schema_version is not {astrVersions[0]}, the only version this check has been written against."
            : $"{strWhat}: schema_version is not {string.Join(" or ", astrVersions)}, the versions this check has been written against.");
    }

    /// <summary>A JSON number read as a plain decimal from its own text, so no value
    /// passes through a binary float. Absent gives null, and so does a JSON null where
    /// the record's version writes "not stated" that way. Any other kind, a number
    /// below 0, or a number written with an exponent, is refused.</summary>
    private static decimal? DOptional(JsonElement oParent, string strKey, string strWhat, bool bNullIsNotStated)
    {
        if (!oParent.TryGetProperty(strKey, out JsonElement o) || (bNullIsNotStated && o.ValueKind == JsonValueKind.Null))
            return null;
        if (o.ValueKind != JsonValueKind.Number || !GcodeSyntax.BTryNumber(o.GetRawText(), out decimal d) || d < 0)
            throw new InvalidDataException($"{strWhat} must be a plain number, 0 or above.");
        return d;
    }
}
