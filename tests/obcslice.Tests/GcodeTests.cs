using System.Text;
using System.Text.Json;
using ObcSlice;

namespace ObcSlice.Tests;

// ---- obcslice gcode check (docs/specs/GCODE-CHECK.md) ------------------------------
// The corpus is files: tests/obcslice.Tests/gcode/bad/*.gcode, each with its expected
// finding kind on its first line, and gcode/good/*.gcode. Cases that need bytes a
// text file cannot keep through git (a lone CR, a NUL, a byte order mark) are built
// here instead.
public static partial class Tests
{
    private static string StrGcodeDir => Path.Combine(AppContext.BaseDirectory, "gcode");
    private static string StrBaseDialect => Path.Combine(AppContext.BaseDirectory, "dialects", "klipper-base.json");
    private static string StrMacroDialect => Path.Combine(StrGcodeDir, "dialect-test-macros.json");
    private static string StrMachines => Path.Combine(StrGcodeDir, "machines.json");
    private static string StrMaterialFile(string strName) => Path.Combine(StrGcodeDir, $"material-{strName}.json");

    private static GcodeCheck.Result GcodeRun(
        byte[] abGcode, string strMachineId = "k2-plus", string strMaterial = "hyper-pla", bool bMacros = true)
    {
        GcodeDialect oDialect = GcodeDialect.Load(bMacros ? [StrBaseDialect, StrMacroDialect] : [StrBaseDialect]);
        GcodeLimits oLimits = GcodeRecords.Limits(
            GcodeRecords.LoadMachine(StrMachines, strMachineId), GcodeRecords.LoadMaterial(StrMaterialFile(strMaterial)));
        return GcodeCheck.Run(new MemoryStream(abGcode), oDialect, oLimits);
    }

    private static GcodeCheck.Result GcodeRun(string strGcode, string strMachineId = "k2-plus", string strMaterial = "hyper-pla")
        => GcodeRun(Encoding.Latin1.GetBytes(strGcode), strMachineId, strMaterial);

    private static string StrKinds(GcodeCheck.Result oResult)
        => string.Join(",", oResult.AFindings.Select(o => o.StrKind).Distinct().Order(StringComparer.Ordinal));

    public static void GcodeCheckRefusesEveryFileInTheBadCorpus()
    {
        string[] astrFiles = Directory.GetFiles(Path.Combine(StrGcodeDir, "bad"), "*.gcode");
        Assert.True(astrFiles.Length >= 34, $"the bad corpus has its files ({astrFiles.Length})");
        // The four files row A5 of the studio plan names.
        foreach (string strNamed in new[] { "nozzle-999", "m500", "outside-envelope", "unknown-macro" })
            Assert.True(astrFiles.Any(s => Path.GetFileName(s) == strNamed + ".gcode"), $"{strNamed}.gcode is in the corpus");

        foreach (string strFile in astrFiles)
        {
            string strName = Path.GetFileName(strFile);
            byte[] ab = File.ReadAllBytes(strFile);
            string strFirst = Encoding.Latin1.GetString(ab).Split('\n')[0].TrimEnd('\r');
            Assert.True(strFirst.StartsWith("; expect: ", StringComparison.Ordinal), $"{strName} states what it expects");
            GcodeCheck.Result oResult = GcodeRun(ab);
            Assert.True(!oResult.BAccepted, $"{strName} is refused");
            // Exactly the expected kind: a file refused for some other reason would
            // pass a looser test while the rule it is here for is broken.
            Assert.Equal($"{strName}: {strFirst["; expect: ".Length..]}", $"{strName}: {StrKinds(oResult)}");
        }
    }

    public static void GcodeCheckAcceptsTheGoodFiles()
    {
        string[] astrFiles = Directory.GetFiles(Path.Combine(StrGcodeDir, "good"), "*.gcode");
        Assert.True(astrFiles.Length >= 2, "the good files are there");
        foreach (string strFile in astrFiles)
        {
            GcodeCheck.Result oResult = GcodeRun(File.ReadAllBytes(strFile));
            Assert.Equal($"{Path.GetFileName(strFile)}: ", $"{Path.GetFileName(strFile)}: {StrKinds(oResult)}");
            Assert.True(oResult.NMoves > 0 && oResult.NCommands > oResult.NMoves, "moves and other commands were counted");
        }
        // With CRLF line ends, as a Windows checkout gives them, and with no line end
        // after the last line.
        string strSquare = File.ReadAllText(Path.Combine(StrGcodeDir, "good", "square.gcode")).ReplaceLineEndings("\n");
        Assert.True(GcodeRun(strSquare.Replace("\n", "\r\n")).BAccepted, "CRLF line ends");
        Assert.True(GcodeRun(strSquare.TrimEnd('\n')).BAccepted, "no line end after the last line");
        // The base dialect alone knows no macro.
        GcodeCheck.Result oNoMacros = GcodeRun(
            File.ReadAllBytes(Path.Combine(StrGcodeDir, "good", "with-macros.gcode")), bMacros: false);
        Assert.Equal("unknown_command", StrKinds(oNoMacros));
    }

    public static void GcodeCheckTakesItsLimitsFromTheRecords()
    {
        // The same file, a second machine: 300 is inside 350 and outside 220.
        const string strWide = "G90\nG1 X300 Y10\n";
        Assert.True(GcodeRun(strWide).BAccepted, "X300 fits k2-plus");
        Assert.Equal("move_outside_envelope", StrKinds(GcodeRun(strWide, "example-bench-fdm")));
        // The envelope's edge is inside; a fraction past it is not.
        Assert.True(GcodeRun("G90\nG1 X100.5\n", "test-low-limits").BAccepted, "the edge itself");
        Assert.Equal("move_outside_envelope", StrKinds(GcodeRun("G90\nG1 X100.51\n", "test-low-limits")));
        Assert.Equal("move_outside_envelope", StrKinds(GcodeRun("G90\nG1 X100.5\nG91\nG1 X.001\n", "test-low-limits")));

        // The same file, a second material: 245 is within CR-PETG's 250 and above Hyper PLA's 230.
        const string strHot = "M104 S245\nM140 S80\n";
        Assert.True(GcodeRun(strHot, strMaterial: "cr-petg").BAccepted, "245 and 80 fit CR-PETG");
        Assert.Equal("bed_temperature_out_of_range,nozzle_temperature_out_of_range", StrKinds(GcodeRun(strHot)));
        Assert.True(GcodeRun("M104 S230\nM140 S60\n").BAccepted, "the maximum itself is allowed");

        // The machine's maximum holds when it is the lower one, and the finding says whose it is.
        GcodeCheck.Result oMachine = GcodeRun("M104 S220\n", "test-low-limits");
        Assert.Equal("nozzle_temperature_out_of_range", StrKinds(oMachine));
        Assert.True(oMachine.AFindings[0].StrDetail.Contains("above 200, the machine record's maximum"), oMachine.AFindings[0].StrDetail);
        Assert.Equal("bed_temperature_out_of_range", StrKinds(GcodeRun("M140 S55\n", "test-low-limits")));

        // A material record with no bed range and a machine with no bed maximum: no
        // limit to hold a bed target to, so only "off" passes.
        Assert.Equal("bed_temperature_no_limit", StrKinds(GcodeRun("M140 S60\n", strMaterial: "ender-fast-pla")));
        Assert.True(GcodeRun("M140 S0\nM104 S240\n", strMaterial: "ender-fast-pla").BAccepted, "bed off, nozzle at its maximum");
        Assert.True(GcodeRun("M140 S50\n", "test-low-limits", "ender-fast-pla").BAccepted, "the machine's bed maximum is a limit");
    }

    public static void GcodeCheckRefusesWhatItCannotReadTheWayThePrinterWould()
    {
        // A lone CR: Klipper splits lines at LF only, so it reads this as one G1 with a
        // stray M parameter. A reader that split at CR would see M500 on its own line.
        Assert.Equal("unreadable_line", StrKinds(GcodeRun("G90\nG1 X10\rM500\n")));
        Assert.Equal("unreadable_line", StrKinds(GcodeRun("G90 ; note\rM500\n")));
        Assert.Equal("unreadable_line", StrKinds(GcodeRun("G90\nG1 X10\0\n")));
        Assert.Equal("unreadable_line", StrKinds(GcodeRun("G90 ; a form feed\f in a comment\n")));
        Assert.Equal("unreadable_line", StrKinds(GcodeRun("G90\nG1 X10 Y10\n")));
        Assert.Equal("unreadable_line", StrKinds(GcodeRun("ï»¿G90\n")));
        Assert.Equal("unreadable_line", StrKinds(GcodeRun("G90 " + new string('X', GcodeSyntax.NMaxCodeChars) + "\n")));
        Assert.Equal("unreadable_line", StrKinds(GcodeRun("; " + new string('x', (1 << 20) + 5) + "\nG90\n")));
        // The same bytes after a ';' are a comment, and a comment is not read.
        Assert.True(GcodeRun("G90 ; cafÃ© \"quoted\" #hash M500\n; M500\n\n   \n").BAccepted, "comments are not read");
        // The last line counts when the file ends without a line end.
        Assert.Equal("persistent_write", StrKinds(GcodeRun("G90\nM500")));
        Assert.Equal("persistent_write", StrKinds(GcodeRun("  save_config  ; lower case, indented\n")));

        // Numbers Klipper's float() would take and this reader does not, and the forms both take.
        foreach (string strBad in new[] { "1e3", "0x10", "nan", "inf", "1_0", "1,5", "--1", "1.2.3", ".", "+", "" })
            Assert.True(!GcodeSyntax.BTryNumber(strBad, out _), $"'{strBad}' is not a number");
        foreach ((string strGood, string strText) in new[] { ("10", "10"), (".5", "0.5"), ("-.5", "-0.5"), ("1.", "1"), ("+2.50", "2.5"), ("-0", "0") })
        {
            Assert.True(GcodeSyntax.BTryNumber(strGood, out decimal d), $"'{strGood}' is a number");
            Assert.Equal(strText, GcodeSyntax.StrNumber(d));
        }
        Assert.Equal("bad_number", StrKinds(GcodeRun("G90\nG1 X" + new string('9', 40) + "\n")));
        Assert.Equal("bad_number", StrKinds(GcodeRun("G90\nG1 X\n")));

        // A finding carries no piece of the file that the syntax did not accept.
        GcodeCheck.Result oOdd = GcodeRun("EVIL\u001b[31m_NAME X=1\nG1 X10<script>\n");
        Assert.True(oOdd.NFindingCount == 2, "two findings");
        foreach (GcodeFinding o in oOdd.AFindings)
            Assert.True(!o.StrDetail.Contains('\u001b') && !o.StrDetail.Contains("script") && o.StrCommand is null or "G1",
                $"finding text is the program's own: {o.StrDetail}");
    }

    public static void GcodeCheckTracksOnlyWhatTheFileEstablishes()
    {
        // Homing one axis leaves the others known.
        Assert.True(GcodeRun("G90\nG1 X10 Y10 Z10\nG28 Z\nG91\nG1 X5 Y5\n").BAccepted, "X and Y survive G28 Z");
        Assert.Equal("position_unknown", StrKinds(GcodeRun("G90\nG1 X10 Y10 Z10\nG28 Z\nG91\nG1 Z5\n")));
        // An extrusion-only move needs no positioning mode; it moves no axis.
        Assert.True(GcodeRun("M83\nG1 E5 F300\n").BAccepted, "extrude before G90");
        // After a macro both the mode and the position are the printer's to know.
        Assert.Equal("position_unknown", StrKinds(GcodeRun("G90\nG1 X10\nEND_PRINT\nG91\nG1 X1\n")));
        // More findings than the record keeps are still counted.
        GcodeCheck.Result oMany = GcodeRun(string.Concat(Enumerable.Repeat("M500\n", 250)));
        Assert.True(oMany.NFindingCount == 250 && oMany.AFindings.Count == GcodeCheck.NMaxFindingsKept, "250 counted, 100 kept");
    }

    public static void GcodeDialectRefusesWhatWouldWeakenTheCheck()
    {
        string strDir = Directory.CreateTempSubdirectory("obcslice-dialect").FullName;
        int n = 0;
        string StrWrite(string strCommands, string strId = "t", string strRecord = GcodeDialect.StrSchema)
        {
            string strPath = Path.Combine(strDir, $"d{n++}.json");
            File.WriteAllText(strPath, $$"""{ "record": "{{strRecord}}", "id": "{{strId}}", "commands": {{strCommands}} }""");
            return strPath;
        }
        void Refused(string strCommands, string strWhat)
            => Assert.Throws<InvalidDataException>(() => GcodeDialect.Load([StrWrite(strCommands)]), strWhat);

        Assert.True(GcodeDialect.Load([StrWrite("""{ "G1": { "role": "move", "params": { "X": "x" } } }""")])
            .OCommands["G1"].ERole == GcodeRole.Move, "a well-formed dialect loads");
        Refused("""{ "M500": {} }""", "a dialect that declares M500");
        Refused("""{ "SAVE_CONFIG": {} }""", "a dialect that declares SAVE_CONFIG");
        Refused("""{ "T0_LOAD": {} }""", "a name with digits inside it");
        Refused("""{ "g1": {} }""", "a lower-case name");
        Refused("""{ "G1": { "parms": { "X": "x" } } }""", "a misspelt field");
        Refused("""{ "G1": { "role": "moves" } }""", "an unknown role");
        Refused("""{ "G1": { "role": "move", "params": { "X": "width" } } }""", "an unknown parameter kind");
        Refused("""{ "G1": { "params": { "X": "x" } } }""", "a coordinate on a command that is not a move");
        Refused("""{ "G1": { "role": "move", "params": { "XY": "x" } } }""", "a two-letter parameter on a traditional command");
        Refused("""{ "MOVE_IT": { "role": "move", "params": { "X": "x" } } }""", "a macro with the role move");
        Refused("""{ "G28": { "params": { "X": "text" } } }""", "text on a traditional command");
        Refused("""{ "START": { "params": { "X": "flag" } } }""", "flag on an extended command");
        Refused("""{ "G1": {}, "G1": {} }""", "a command declared twice in one file");
        Refused("""{ "M104": { "params": { "S": "number", "S": "nozzle_temperature" } } }""", "a parameter declared twice");
        Refused("""[]""", "commands that are not an object");
        Assert.Throws<InvalidDataException>(() => GcodeDialect.Load([StrWrite("{}", strRecord: "obc-gcode-dialect/9")]), "another schema");
        Assert.Throws<InvalidDataException>(() => GcodeDialect.Load([StrWrite("{}", strId: "Has Space")]), "an unsafe id");
        // Two files may not declare the same command, or carry the same id: which one
        // wins must not depend on the order they are named in.
        Assert.Throws<InvalidDataException>(() => GcodeDialect.Load(
            [StrBaseDialect, StrWrite("""{ "M104": { "params": { "S": "number" } } }""")]), "M104 redeclared without its temperature");
        Assert.Throws<InvalidDataException>(() => GcodeDialect.Load(
            [StrBaseDialect, StrWrite("{}", strId: "klipper-base")]), "the same id twice");
        Assert.Throws<FileNotFoundException>(() => GcodeDialect.Load([Path.Combine(strDir, "absent.json")]), "a missing file");
        Directory.Delete(strDir, recursive: true);
    }

    public static void GcodeRecordsRefuseARecordTheyWereNotWrittenAgainst()
    {
        string strDir = Directory.CreateTempSubdirectory("obcslice-records").FullName;
        string strM = Path.Combine(strDir, "machines.json");
        void MachineRefused(string strJson, string strWhat)
        {
            File.WriteAllText(strM, strJson);
            Assert.Throws<InvalidDataException>(() => GcodeRecords.LoadMachine(strM, "m"), strWhat);
        }
        const string strEnv = "\"envelope_mm\": { \"x\": 100, \"y\": 100, \"z\": 100 }";
        File.WriteAllText(strM, $$"""{ "machines": [ { "schema_version": 0, "machine_id": "m", {{strEnv}} } ] }""");
        Assert.True(GcodeRecords.LoadMachine(strM, "m").DMaxNozzleC is null, "a machine with no constraints loads");
        MachineRefused($$"""{ "machines": [ { "schema_version": 1, "machine_id": "m", {{strEnv}} } ] }""", "schema_version 1");
        MachineRefused($$"""{ "machines": [ { "machine_id": "m", {{strEnv}} } ] }""", "no schema_version");
        MachineRefused($$"""{ "machines": [ { "schema_version": 0, "machine_id": "other", {{strEnv}} } ] }""", "machine not listed");
        MachineRefused($$"""{ "machines": [ { "schema_version": 0, "machine_id": "m", {{strEnv}} }, { "schema_version": 0, "machine_id": "m", {{strEnv}} } ] }""", "machine listed twice");
        MachineRefused("""{ "machines": [ { "schema_version": 0, "machine_id": "m" } ] }""", "no envelope");
        MachineRefused("""{ "machines": [ { "schema_version": 0, "machine_id": "m", "envelope_mm": { "x": 100, "y": 0, "z": 100 } } ] }""", "an axis of size 0");
        MachineRefused("""{ "machines": [ { "schema_version": 0, "machine_id": "m", "envelope_mm": { "x": 1e2, "y": 100, "z": 100 } } ] }""", "a size with an exponent");
        MachineRefused("""{ "machines": [ { "schema_version": 0, "machine_id": "m", "envelope_mm": { "x": "100", "y": 100, "z": 100 } } ] }""", "a size that is a string");
        MachineRefused($$"""{ "machines": [ { "schema_version": 0, "machine_id": "m", {{strEnv}}, "constraints": { "max_nozzle_temp_c": "hot" } } ] }""", "a maximum that is not a number");
        MachineRefused("not json", "not JSON");
        Assert.Throws<ArgumentException>(() => GcodeRecords.LoadMachine(strM, "M 1"), "an unsafe machine id");

        string strMat = Path.Combine(strDir, "material.json");
        void MaterialRefused(string strJson, string strWhat)
        {
            File.WriteAllText(strMat, strJson);
            Assert.Throws<InvalidDataException>(() => GcodeRecords.LoadMaterial(strMat), strWhat);
        }
        MaterialRefused("""{ "schema_version": 0, "id": "material/x", "attributes": { "normalised": { "bed_temp_c": { "max": 60 } } } }""", "no nozzle maximum");
        MaterialRefused("""{ "schema_version": 0, "id": "material/x", "attributes": { "normalised": { "nozzle_temp_c": { "min": 190 } } } }""", "a nozzle range with no maximum");
        MaterialRefused("""{ "schema_version": 2, "id": "material/x", "attributes": { "normalised": { "nozzle_temp_c": { "max": 230 } } } }""", "schema_version 2");
        MaterialRefused("""{ "schema_version": 0, "id": "electronic/x", "attributes": { "normalised": { "nozzle_temp_c": { "max": 230 } } } }""", "a record that is not a material");
        MaterialRefused("""{ "schema_version": 0, "id": "material/x", "attributes": { "normalised": { "nozzle_temp_c": { "max": -5 } } } }""", "a negative maximum");
        Directory.Delete(strDir, recursive: true);
    }

    public static void GcodeCheckCliWritesARecordForBothVerdicts()
    {
        string strDir = Directory.CreateTempSubdirectory("obcslice-gcode").FullName;
        string strOut = Path.Combine(strDir, "check.json");
        int NRun(string strGcode, string strOutFile, string strMachineId = "k2-plus") => ObcSlice.Program.Main(new[]
        {
            "gcode", "check", "--gcode", strGcode, "--machines", StrMachines, "--machine-id", strMachineId,
            "--material", StrMaterialFile("hyper-pla"), "--dialect", StrBaseDialect, "--dialect", StrMacroDialect,
            "--out", strOutFile,
        });

        string strGood = Path.Combine(StrGcodeDir, "good", "square.gcode");
        Assert.True(NRun(strGood, strOut) == 0, "an accepted file exits 0");
        byte[] abFirst = File.ReadAllBytes(strOut);
        using (JsonDocument oDoc = JsonDocument.Parse(abFirst))
        {
            JsonElement oRoot = oDoc.RootElement;
            Assert.Equal(GcodeCheck.StrSchema, oRoot.GetProperty("record").GetString()!);
            Assert.Equal("accepted", oRoot.GetProperty("verdict").GetString()!);
            Assert.Equal(SliceRecord.StrHashFile(strGood), oRoot.GetProperty("gcode").GetProperty("sha256").GetString()!);
            Assert.Equal(SliceRecord.StrHashFile(StrMachines), oRoot.GetProperty("machine").GetProperty("file_sha256").GetString()!);
            Assert.Equal(SliceRecord.StrHashFile(StrMaterialFile("hyper-pla")), oRoot.GetProperty("material").GetProperty("file_sha256").GetString()!);
            Assert.Equal("material/creality-hyper-pla", oRoot.GetProperty("material").GetProperty("id").GetString()!);
            Assert.Equal(SliceRecord.StrHashFile(StrBaseDialect), oRoot.GetProperty("dialects")[0].GetProperty("file_sha256").GetString()!);
            Assert.Equal("test-macros", oRoot.GetProperty("dialects")[1].GetProperty("id").GetString()!);
            JsonElement oLimits = oRoot.GetProperty("limits");
            Assert.Equal("350", oLimits.GetProperty("x_mm").GetProperty("max").GetString()!);
            Assert.Equal("230", oLimits.GetProperty("nozzle_c").GetProperty("max").GetString()!);
            Assert.Equal("material", oLimits.GetProperty("nozzle_c").GetProperty("from").GetString()!);
            Assert.Equal("60", oLimits.GetProperty("bed_c").GetProperty("max").GetString()!);
            Assert.True(oRoot.GetProperty("finding_count").GetInt32() == 0, "no findings");
            Assert.True(oRoot.GetProperty("not_checked").GetArrayLength() == GcodeCheck.AstrNotChecked.Length, "what is not checked is in the record");
        }
        // Same inputs, same bytes: the record holds no time and no path.
        Assert.True(NRun(strGood, Path.Combine(strDir, "again.json")) == 0, "second run");
        Assert.True(abFirst.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(strDir, "again.json"))), "the record is byte-identical");

        string strBad = Path.Combine(StrGcodeDir, "bad", "nozzle-999.gcode");
        Assert.True(NRun(strBad, strOut) == 1, "a refused file exits 1");
        using (JsonDocument oDoc = JsonDocument.Parse(File.ReadAllBytes(strOut)))
        {
            JsonElement oRoot = oDoc.RootElement;
            Assert.Equal("refused", oRoot.GetProperty("verdict").GetString()!);
            Assert.Equal(SliceRecord.StrHashFile(strBad), oRoot.GetProperty("gcode").GetProperty("sha256").GetString()!);
            JsonElement oFinding = oRoot.GetProperty("findings")[0];
            Assert.Equal("nozzle_temperature_out_of_range", oFinding.GetProperty("kind").GetString()!);
            Assert.Equal("M104", oFinding.GetProperty("command").GetString()!);
            Assert.True(oFinding.GetProperty("line").GetInt32() == 2, "the finding names line 2");
            Assert.Equal("M104 S 999 is above 230, the material record's maximum", oFinding.GetProperty("detail").GetString()!);
        }

        // Invalid arguments and inputs exit 2 and leave no record behind.
        string strNone = Path.Combine(strDir, "none.json");
        Assert.True(NRun(strGood, strNone, "no-such-machine") == 2, "an unknown machine exits 2");
        Assert.True(NRun(Path.Combine(strDir, "absent.gcode"), strNone) == 2, "a missing G-code file exits 2");
        Assert.True(NRun(strGood, strGood) == 2, "--out naming the G-code file exits 2");
        Assert.True(ObcSlice.Program.Main(new[] { "gcode", "check", "--gcode", strGood, "--out", strNone }) == 2, "missing flags exit 2");
        Assert.True(ObcSlice.Program.Main(new[] { "gcode", "send" }) == 2, "an unknown gcode command exits 2");
        Assert.True(!File.Exists(strNone), "no record was written for an invalid run");
        Assert.True(File.ReadAllText(strGood).StartsWith("; A 20 mm square", StringComparison.Ordinal), "the G-code file is untouched");
        Directory.Delete(strDir, recursive: true);
    }
}
