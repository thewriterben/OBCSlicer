namespace ObcSlice;

/// <summary>`obcslice gcode check`: hold one G-code file to a machine record, a
/// material record and a list of expected commands, and write the check record.</summary>
public static class GcodeCommand
{
    public const string StrUsage = """
        obcslice gcode check --gcode FILE --machines JSON --machine-id ID --material JSON
                             --dialect JSON [--dialect JSON]... --out FILE

        Reads the G-code itself and refuses it unless every command is declared by a
        dialect (obc-gcode-dialect/0.1), every nozzle and bed target is within the
        material record's maximum (OpenPartsCore) and the machine's (OpenBuildCore
        machines.json), and every move stays inside the machine's envelope. Writes
        <FILE> (canonical JSON, obc-gcode-check/0.1) for an accepted and for a refused
        file. Sends nothing anywhere. docs/specs/GCODE-CHECK.md has the rules.
        Exit codes: 0 accepted, 1 refused (record written), 2 invalid arguments or inputs.
        """;

    private const int NMaxFindingsPrinted = 20;

    public static int Run(string[] args)
    {
        if (args.Length < 2 || args[1] is "--help" or "-h")
        {
            Console.WriteLine(StrUsage);
            return args.Length < 2 ? 2 : 0;
        }
        if (args[1] != "check")
            throw new ArgumentException($"Unknown gcode command '{args[1]}'. Only 'check' exists.");

        string? strGcode = null, strMachines = null, strMachineId = null, strMaterial = null, strOut = null;
        List<string> astrDialects = new();
        for (int i = 2; i < args.Length; i++)
        {
            string StrNext(string strFlag) => i + 1 < args.Length
                ? args[++i] : throw new ArgumentException($"{strFlag} needs a value.");
            switch (args[i])
            {
                case "--gcode": strGcode = StrNext("--gcode"); break;
                case "--machines": strMachines = StrNext("--machines"); break;
                case "--machine-id": strMachineId = StrNext("--machine-id"); break;
                case "--material": strMaterial = StrNext("--material"); break;
                case "--dialect": astrDialects.Add(StrNext("--dialect")); break;
                case "--out": strOut = StrNext("--out"); break;
                default: throw new ArgumentException($"Unknown argument '{args[i]}'.");
            }
        }
        if (strGcode is null || strMachines is null || strMachineId is null || strMaterial is null
            || strOut is null || astrDialects.Count == 0)
            throw new ArgumentException(
                "--gcode, --machines, --machine-id, --material, --out and at least one --dialect are all required.");
        string strOutFull = Path.GetFullPath(strOut);
        foreach (string strIn in astrDialects.Append(strGcode).Append(strMachines).Append(strMaterial))
            if (string.Equals(Path.GetFullPath(strIn), strOutFull, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("--out names one of the input files.");

        GcodeRecords.Machine oMachine = GcodeRecords.LoadMachine(strMachines, strMachineId);
        GcodeRecords.Material oMaterial = GcodeRecords.LoadMaterial(strMaterial);
        GcodeDialect oDialect = GcodeDialect.Load(astrDialects);
        GcodeLimits oLimits = GcodeRecords.Limits(oMachine, oMaterial);
        if (!File.Exists(strGcode))
            throw new FileNotFoundException($"not found: {strGcode}");

        GcodeCheck.Result oResult;
        using (FileStream oStream = File.OpenRead(strGcode))
            oResult = GcodeCheck.Run(oStream, oDialect, oLimits);
        File.WriteAllBytes(strOutFull, GcodeCheck.BuildRecord(
            Path.GetFileName(strGcode), oResult, oMachine, oMaterial, oDialect, oLimits));

        // Everything printed below is made of text this program wrote or checked:
        // a finding never carries a piece of the file that the syntax did not accept.
        if (oResult.BAccepted)
        {
            Console.WriteLine(
                $"accepted: {oResult.NCommands} commands, {oResult.NMoves} moves, sha256 {oResult.StrGcodeSha256}");
            return 0;
        }
        Console.WriteLine($"refused: {oResult.NFindingCount} finding(s), sha256 {oResult.StrGcodeSha256}");
        foreach (GcodeFinding o in oResult.AFindings.Take(NMaxFindingsPrinted))
            Console.WriteLine($"  line {o.NLine}: {o.StrKind}: {o.StrDetail}");
        if (oResult.NFindingCount > NMaxFindingsPrinted)
            Console.WriteLine($"  ... and {oResult.NFindingCount - NMaxFindingsPrinted} more; the record holds the first {GcodeCheck.NMaxFindingsKept}.");
        return 1;
    }
}
