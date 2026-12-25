using System.Text;
using System.Text.Json;
using KvStudioMcp.Mcp;
using KvStudioMcp.Models;
using KvStudioMcp.Services;

Console.OutputEncoding = new UTF8Encoding(false);

if (args.Length > 0 && args[0] == "--cli")
{
    var exitCode = RunCli(args.Skip(1).ToArray());
    Environment.Exit(exitCode);
}
else
{
    var server = new McpServer();
    await server.RunStdioAsync();
}

static int RunCli(string[] cliArgs)
{
    var opts = new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    if (cliArgs.Length == 0)
    {
        Console.WriteLine("Usage: KvStudioMcp --cli <info|dialogs|gen-demo <path>|validate <path>|import <path>|build|save|selftest>");
        return 1;
    }

    var cmd = cliArgs[0].ToLowerInvariant();
    var driver = new KvsUiaDriver();

    try
    {
        switch (cmd)
        {
            case "info":
                Console.WriteLine(JsonSerializer.Serialize(driver.GetProjectInfo(), opts));
                return 0;

            case "dialogs":
                Console.WriteLine(JsonSerializer.Serialize(driver.InspectOpenDialogs(), opts));
                return 0;

            case "probe-dup":
            {
                var xmlPath = Path.GetFullPath(cliArgs[1]);
                Console.WriteLine(JsonSerializer.Serialize(driver.ProbeDialogByImport(xmlPath), opts));
                return 0;
            }

            case "gen-demo":
            {
                var outPath = cliArgs.Length > 1
                    ? Path.GetFullPath(cliArgs[1])
                    : Path.GetFullPath("demo_cylinder_v2.xml");
                var payload = BuildDemoPayload();
                var doc = IecXmlGenerator.BuildDocument(payload);
                Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                doc.Save(outPath);
                var (ok, errs) = IecXmlGenerator.ValidateXmlFile(outPath);
                Console.WriteLine(JsonSerializer.Serialize(new { success = ok, outPath, xsdErrors = errs }, opts));
                return ok ? 0 : 2;
            }

            case "validate":
            {
                var xmlPath = Path.GetFullPath(cliArgs[1]);
                var (ok, errs) = IecXmlGenerator.ValidateXmlFile(xmlPath);
                Console.WriteLine(JsonSerializer.Serialize(new { valid = ok, xmlPath, errors = errs }, opts));
                return ok ? 0 : 2;
            }

            case "import":
            {
                var xmlPath = Path.GetFullPath(cliArgs[1]);
                var res = driver.ImportIecXml(xmlPath, overwriteExisting: true, validateXsd: true);
                Console.WriteLine(JsonSerializer.Serialize(res, opts));
                return 0;
            }

            case "import-st":
            {
                if (cliArgs.Length < 3)
                {
                    Console.WriteLine("Usage: KvStudioMcp --cli import-st <outXmlPath> <stFile1> [stFile2 ...]");
                    return 1;
                }
                var outXml = Path.GetFullPath(cliArgs[1]);
                var stFiles = cliArgs.Skip(2).ToArray();
                var (payload, summary) = StSourceParser.ParseFiles(stFiles, new StSourceParser.ParseOptions("StdLib_V2"));
                Directory.CreateDirectory(Path.GetDirectoryName(outXml)!);
                IecXmlGenerator.BuildDocument(payload).Save(outXml);
                var (ok, errs) = IecXmlGenerator.ValidateXmlFile(outXml);
                if (!ok)
                {
                    Console.WriteLine(JsonSerializer.Serialize(new { success = false, stage = "xsd", outXml, xsdErrors = errs, summary }, opts));
                    return 2;
                }
                var importRes = driver.ImportIecXml(outXml, overwriteExisting: true, validateXsd: false);
                var buildRes = driver.BuildAndGetOutput();
                Console.WriteLine(JsonSerializer.Serialize(new { success = buildRes.Passed, outXml, summary, importRes, buildRes }, opts));
                return buildRes.Passed ? 0 : 2;
            }

            case "build":
            {
                var res = driver.BuildAndGetOutput();
                Console.WriteLine(JsonSerializer.Serialize(res, opts));
                return res.Passed ? 0 : 2;
            }

            case "save":
                Console.WriteLine(JsonSerializer.Serialize(driver.SaveProject(), opts));
                return 0;

            case "set-order":
            {
                var mods = cliArgs.Skip(1).ToList();
                Console.WriteLine(JsonSerializer.Serialize(driver.SetModuleExecutionOrder(mods, buildAfterReorder: false), opts));
                return 0;
            }

            case "ethercat":
            {
                if (cliArgs.Length < 3)
                {
                    Console.WriteLine("Usage: KvStudioMcp --cli ethercat <import|export> <xmlPath>");
                    return 1;
                }
                Console.WriteLine(JsonSerializer.Serialize(driver.ManageEtherCatConfig(cliArgs[1], cliArgs[2]), opts));
                return 0;
            }

            case "selftest":
                return RunOfflineSelfTest(opts);

            default:
                Console.Error.WriteLine($"Unknown CLI command: {cmd}");
                return 1;
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { success = false, error = ex.Message }, opts));
        return 1;
    }
}

static IecProjectPayload BuildDemoPayload() => new(
    ProjectName: "AiCylinderDemoV2",
    Structs: new List<IecStructDef>
    {
        new("ST_CylCmdV2", new List<IecVarDef>
        {
            new("bExtend", "BOOL", Comment: "伸出指令"),
            new("bRetract", "BOOL", Comment: "缩回指令")
        }, Comment: "气缸控制指令结构体V2")
    },
    FunctionBlocks: new List<IecFunctionBlockDef>
    {
        new(
            Name: "FB_CylinderV2",
            Comment: "AI自动生成双电磁阀气缸FB(含EN/ENO对齐)",
            InputVars: new List<IecVarDef>
            {
                new("i_stCmd", "ST_CylCmdV2", Comment: "控制指令"),
                new("i_bExtSensor", "BOOL", Comment: "伸出到位磁簧"),
                new("i_bRetSensor", "BOOL", Comment: "缩回到位磁簧")
            },
            OutputVars: new List<IecVarDef>
            {
                new("o_bExtValve", "BOOL", Comment: "伸出电磁阀"),
                new("o_bRetValve", "BOOL", Comment: "缩回电磁阀"),
                new("o_bInPos", "BOOL", Comment: "动作到位")
            },
            LocalVars: new List<IecVarDef>
            {
                new("m_bLastExt", "BOOL", InitialValue: "FALSE", Comment: "上次伸出记忆")
            },
            StCode: """
IF i_stCmd.bExtend AND NOT i_stCmd.bRetract THEN
    o_bExtValve := TRUE;
    o_bRetValve := FALSE;
    m_bLastExt := TRUE;
ELSIF i_stCmd.bRetract AND NOT i_stCmd.bExtend THEN
    o_bExtValve := FALSE;
    o_bRetValve := TRUE;
    m_bLastExt := FALSE;
END_IF;

o_bInPos := (o_bExtValve AND i_bExtSensor) OR (o_bRetValve AND i_bRetSensor);
""")
    },
    Programs: new List<IecProgramDef>
    {
        new(
            Name: "PRG_AiDemoV2",
            Comment: "AI自动生成主程序V2",
            LocalVars: new List<IecVarDef>
            {
                new("fbCyl1", "FB_CylinderV2", Comment: "1号气缸功能块实例"),
                new("stCyl1Cmd", "ST_CylCmdV2", Comment: "1号气缸指令"),
                new("bCyl1InPos", "BOOL", Comment: "1号气缸到位状态")
            },
            StCode: """
fbCyl1(
    i_stCmd := stCyl1Cmd,
    i_bExtSensor := FALSE,
    i_bRetSensor := TRUE,
    o_bInPos => bCyl1InPos
);
""")
    },
    GlobalVars: new List<IecVarDef>
    {
        new("g_bAiDemoV2Ready", "BOOL", InitialValue: "FALSE", Comment: "AI测试全局变量V2")
    }
);

static int RunOfflineSelfTest(JsonSerializerOptions opts)
{
    var tempXml = Path.Combine(Path.GetTempPath(), "kvstudio_mcp_selftest.xml");
    var payload = BuildDemoPayload();
    var doc = IecXmlGenerator.BuildDocument(payload);
    doc.Save(tempXml);

    var (valid, xsdErrors) = IecXmlGenerator.ValidateXmlFile(tempXml);

    var sampleOutput = """
转换结果 NG (错误数量:5  警告数量:0)
  PRG_AiDemo(行:00001)(ST行: 0004)[错误 1320]:"ENO := FALSE": 不能使用 := 指定OUT参数。务必使用 =>。
  FB_CylinderDemo(行:00001)(ST行: 0002)[错误 1232]:"EN.bExtend": 发现非法的字符串。
""";
    var parsed = OutputParser.Parse(sampleOutput);
    var ok = valid && !parsed.Passed && parsed.ErrorCount == 5 && parsed.Diagnostics.Count == 2 && parsed.Diagnostics[0].StLine == 4;

    Console.WriteLine(JsonSerializer.Serialize(new
    {
        selfTestPassed = ok,
        xsdValid = valid,
        xsdErrors,
        parsedSample = parsed
    }, opts));

    return ok ? 0 : 1;
}
