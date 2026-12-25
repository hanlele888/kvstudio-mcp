using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using KvStudioMcp.Models;
using KvStudioMcp.Services;

namespace KvStudioMcp.Mcp;

public sealed class McpServer
{
    private readonly KvsUiaDriver _driver = new();
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private static readonly JsonSerializerOptions PrettyOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public async Task RunStdioAsync()
    {
        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);

        using var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        using var writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };

        while (true)
        {
            var line = await reader.ReadLineAsync();
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            try
            {
                var req = JsonNode.Parse(line)?.AsObject();
                if (req is null) continue;

                var id = req["id"];
                var method = req["method"]?.GetValue<string>() ?? "";
                var @params = req["params"]?.AsObject();

                // Notifications (no id) do not get a response
                if (id is null)
                {
                    continue;
                }

                JsonNode? result;
                try
                {
                    result = method switch
                    {
                        "initialize" => HandleInitialize(@params),
                        "ping" => new JsonObject(),
                        "tools/list" => HandleToolsList(),
                        "tools/call" => HandleToolsCall(@params),
                        _ => throw new NotSupportedException($"Unknown method: {method}")
                    };

                    var resp = new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = id.DeepClone(),
                        ["result"] = result
                    };
                    await writer.WriteLineAsync(resp.ToJsonString(JsonOpts));
                }
                catch (Exception ex)
                {
                    var err = new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = id.DeepClone(),
                        ["error"] = new JsonObject
                        {
                            ["code"] = -32603,
                            ["message"] = ex.Message
                        }
                    };
                    await writer.WriteLineAsync(err.ToJsonString(JsonOpts));
                }
            }
            catch (Exception ex)
            {
                await Console.Error.WriteLineAsync($"[kvstudio-mcp] parse error: {ex.Message}");
            }
        }
    }

    private static JsonObject HandleInitialize(JsonObject? @params)
    {
        var clientVersion = @params?["protocolVersion"]?.GetValue<string>() ?? "2024-11-05";
        return new JsonObject
        {
            ["protocolVersion"] = clientVersion,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject { ["listChanged"] = false }
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "kvstudio-mcp",
                ["version"] = "1.0.0"
            }
        };
    }

    private static JsonObject HandleToolsList()
    {
        var tools = new JsonArray
        {
            ToolSchema(
                "kvs_get_project_info",
                "获取当前已打开的 KV STUDIO (KV-X) 工程信息：窗口标题、PLC型号、状态栏及完整工程树（单元配置、变量组、数据类型、程序模块、功能块）。",
                new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }),

            ToolSchema(
                "kvs_generate_iec_xml",
                "将本地 .st 源码文件 (stFilePaths，推荐、毫秒级直读免吐长 JSON) 和/或结构化 payload 生成标准 IEC 61131-10 XML 文件，自动补齐 KV-X 的 EN(0)/ENO(1) 引脚并执行严格 XSD 校验。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("outputPath"),
                    ["properties"] = new JsonObject
                    {
                        ["outputPath"] = new JsonObject { ["type"] = "string", ["description"] = "输出 XML 文件绝对路径" },
                        ["stFilePaths"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["items"] = new JsonObject { ["type"] = "string" },
                            ["description"] = "推荐：本地 .st 源码文件绝对路径列表（支持单文件或多文件合并，自动解析 TYPE/FUNCTION_BLOCK/FUNCTION/PROGRAM 及中文注释）"
                        },
                        ["projectName"] = new JsonObject { ["type"] = "string", ["default"] = "AiGenerated", ["description"] = "生成 XML 的 ContentHeader 项目名称" },
                        ["embedHeaderComment"] = new JsonObject { ["type"] = "boolean", ["default"] = true, ["description"] = "是否将 .st 文件声明前的多行头部注释自动前置写入 ST 正文顶部，便于在 KV STUDIO 内直接阅读" },
                        ["includeGlobalVars"] = new JsonObject { ["type"] = "boolean", ["default"] = false, ["description"] = "默认 false（严格遵守全局变量走自定义分组 TSV 的两层分离规范）" },
                        ["payload"] = PayloadSchema()
                    }
                }),

            ToolSchema(
                "kvs_import_iec_xml",
                "通过 Windows UI Automation 操控当前 KV STUDIO 执行「文件 -> 导入 -> IEC 61131-10 XML 导入」，自动选择文件并处理确认/覆盖弹窗（不修改二进制工程文件）。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("xmlFilePath"),
                    ["properties"] = new JsonObject
                    {
                        ["xmlFilePath"] = new JsonObject { ["type"] = "string", ["description"] = "待导入的 IEC 61131-10 XML 文件绝对路径" },
                        ["overwriteExisting"] = new JsonObject { ["type"] = "boolean", ["default"] = true, ["description"] = "遇同名对象时是否自动覆盖" },
                        ["validateXsd"] = new JsonObject { ["type"] = "boolean", ["default"] = true, ["description"] = "导入前是否执行本地 XSD 校验" }
                    }
                }),

            ToolSchema(
                "kvs_generate_and_import",
                "一站式高速闭环工具：支持直接传入本地 .st 文件路径列表 (stFilePaths，推荐，省去大模型重复生成长 JSON) 和/或 payload -> 生成 IEC 61131-10 XML -> 本地 XSD 校验 -> 自动导入 KV STUDIO -> 可选自动执行转换编译并返回全部报错（含模块名、ST行号、错误码）。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["outputPath"] = new JsonObject { ["type"] = "string", ["description"] = "可选 XML 保存路径，默认保存在本地临时目录" },
                        ["stFilePaths"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["items"] = new JsonObject { ["type"] = "string" },
                            ["description"] = "推荐：本地 .st 源码文件绝对路径列表（支持一次合并导入多个 .st 文件）"
                        },
                        ["projectName"] = new JsonObject { ["type"] = "string", ["default"] = "AiGenerated", ["description"] = "生成 XML 的 ContentHeader 项目名称" },
                        ["embedHeaderComment"] = new JsonObject { ["type"] = "boolean", ["default"] = true, ["description"] = "是否将 .st 文件头部大块说明注释保留到 ST 正文顶部" },
                        ["includeGlobalVars"] = new JsonObject { ["type"] = "boolean", ["default"] = false, ["description"] = "默认 false（不把 VAR_GLOBAL 写入 XML）" },
                        ["payload"] = PayloadSchema(),
                        ["overwriteExisting"] = new JsonObject { ["type"] = "boolean", ["default"] = true },
                        ["buildAfterImport"] = new JsonObject { ["type"] = "boolean", ["default"] = true, ["description"] = "导入完成后是否自动触发转换(Ctrl+F9)并抓取编译输出" }
                    }
                }),

            ToolSchema(
                "kvs_build_and_get_output",
                "触发 KV STUDIO 工具栏「转换(Ctrl+F9)」编译当前工程，并通过输出窗口右键「复制」抓回纯文本结果及结构化错误/警告列表。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["timeoutSeconds"] = new JsonObject { ["type"] = "integer", ["default"] = 30 }
                    }
                }),

            ToolSchema(
                "kvs_generate_variables_tsv",
                "生成 KV STUDIO Ver.12G 标准 Tab 分隔全局变量表(TSV)（精确匹配 Ver.12G 列序：变量名/数据类型/分配目标/值/保持/常数/OPC UA/文件导出/注释 1，Windows CRLF 换行），可直接粘贴到「变量编辑」表格的「变量名」列。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("variables"),
                    ["properties"] = new JsonObject
                    {
                        ["outputPath"] = new JsonObject { ["type"] = "string", ["description"] = "可选保存路径(.txt/.tsv)" },
                        ["moduleName"] = new JsonObject { ["type"] = "string", ["default"] = "(Default)", ["description"] = "群组名（仅 includeGroupColumn=true 时输出）" },
                        ["includeHeader"] = new JsonObject { ["type"] = "boolean", ["default"] = false, ["description"] = "是否包含表头行（直接粘贴到变量表时保持 false）" },
                        ["includeGroupColumn"] = new JsonObject { ["type"] = "boolean", ["default"] = false, ["description"] = "是否包含最左侧「群组名」列（从「变量名」列起粘贴时保持 false）" },
                        ["copyToClipboard"] = new JsonObject { ["type"] = "boolean", ["default"] = true },
                        ["variables"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["items"] = VarSchema()
                        }
                    }
                }),

            ToolSchema(
                "kvs_save_project",
                "保存当前打开的 KV STUDIO 工程（Ctrl+S）。",
                new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }),

            ToolSchema(
                "kvs_toggle_simulator",
                "启动模拟器（模拟器(Ctrl+F2)）或退出返回编辑器（返回编辑器(Ctrl+F1)）。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("start"),
                    ["properties"] = new JsonObject
                    {
                        ["start"] = new JsonObject { ["type"] = "boolean", ["description"] = "true=启动模拟器，false=返回编辑器" }
                    }
                }),

            ToolSchema(
                "kvs_inspect_dialogs",
                "诊断工具：列出当前 KV STUDIO 进程下所有可见窗口/弹窗的标题、文本与按钮列表。",
                new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }),

            ToolSchema(
                "kvs_screenshot",
                "截取当前 KV STUDIO 主窗口或模态弹窗画面并保存为 PNG，返回图片路径及屏幕坐标矩形（仅截 KV STUDIO 窗口）。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["outputPath"] = new JsonObject { ["type"] = "string", ["description"] = "可选输出 PNG 路径" },
                        ["target"] = new JsonObject { ["type"] = "string", ["default"] = "main", ["description"] = "main=主窗口（包含盖在上面的弹窗），modal=仅当前模态弹窗" },
                        ["bringToFront"] = new JsonObject { ["type"] = "boolean", ["default"] = true }
                    }
                }),

            ToolSchema(
                "kvs_dump_ui_tree",
                "读取 KV STUDIO 主窗口或模态弹窗的 UIA 控件树及屏幕坐标，可按 automationId 或 nameContains 定位局部子树。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["target"] = new JsonObject { ["type"] = "string", ["default"] = "auto", ["description"] = "auto=有弹窗优先弹窗否则主窗口，main=主窗口，modal=弹窗" },
                        ["automationId"] = new JsonObject { ["type"] = "string", ["description"] = "可选：从指定 AutomationId 子控件开始展开" },
                        ["nameContains"] = new JsonObject { ["type"] = "string", ["description"] = "可选：从名称包含该关键词的子控件开始展开" },
                        ["maxDepth"] = new JsonObject { ["type"] = "integer", ["default"] = 6 },
                        ["maxNodes"] = new JsonObject { ["type"] = "integer", ["default"] = 200 }
                    }
                }),

            ToolSchema(
                "kvs_ui_action",
                "受控 GUI 操控（带进程安全围栏，严格限定只允许操作 Kvs.exe 窗口，已支持浮窗/右键菜单焦点保护）：执行 click/double_click/right_click/send_keys/paste_text/scroll。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("action"),
                    ["properties"] = new JsonObject
                    {
                        ["action"] = new JsonObject { ["type"] = "string", ["description"] = "click | double_click | right_click | send_keys | paste_text | scroll" },
                        ["x"] = new JsonObject { ["type"] = "integer", ["description"] = "X 坐标（屏幕绝对坐标，或 relativeToWindow=true 时为窗口相对偏移）" },
                        ["y"] = new JsonObject { ["type"] = "integer", ["description"] = "Y 坐标（屏幕绝对坐标，或 relativeToWindow=true 时为窗口相对偏移）" },
                        ["relativeToWindow"] = new JsonObject { ["type"] = "boolean", ["default"] = false },
                        ["keys"] = new JsonObject { ["type"] = "string", ["description"] = "send_keys 使用的 SendKeys 字符串（如 ^v, {DOWN}, {ENTER}, {RIGHT}）" },
                        ["text"] = new JsonObject { ["type"] = "string", ["description"] = "paste_text 使用的待粘贴文本（通过剪贴板 + Ctrl+V）" },
                        ["scrollDelta"] = new JsonObject { ["type"] = "integer", ["default"] = -360 },
                        ["delayMs"] = new JsonObject { ["type"] = "integer", ["default"] = 250 }
                    }
                }),

            ToolSchema(
                "kvs_delete_items",
                "按依赖反序（程序模块 -> 功能块/函数 -> 结构体 -> 变量组）一键安全删除 KV STUDIO 工程树中的多余对象。内置系统/默认节点保护白名单，并在点击确认前二次核验弹窗文本包含目标名称。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["programs"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["items"] = new JsonObject { ["type"] = "string" },
                            ["description"] = "待删除的程序模块名列表（如 [\"PRG_AiDemoV2\", \"PRG_CylTest\"]）"
                        },
                        ["functionBlocks"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["items"] = new JsonObject { ["type"] = "string" },
                            ["description"] = "待删除的功能块/函数名列表（如 [\"FB_Cylinder\", \"FB_CylinderV2\"]）"
                        },
                        ["structs"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["items"] = new JsonObject { ["type"] = "string" },
                            ["description"] = "待删除的数据类型/结构体名列表（如 [\"ST_CylCmdV2\"]）"
                        },
                        ["varGroups"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["items"] = new JsonObject { ["type"] = "string" },
                            ["description"] = "待删除的自定义变量组名列表（如 [\"G_CylTest\"]，注意删组后组内变量会退回 (Default)）"
                        },
                        ["buildAfterDelete"] = new JsonObject
                        {
                            ["type"] = "boolean",
                            ["default"] = false,
                            ["description"] = "删除完成后是否自动执行转换编译(Ctrl+F9)检查残留引用"
                        }
                    }
                }),

            ToolSchema(
                "kvs_manage_var_group",
                "一站式管理 KV STUDIO 全局自定义变量分组：支持新建分组(create)、向指定分组粘贴 TSV/变量列表(paste_tsv)、清空分组内全部变量行(clear_group，如清理 (Default) 测试残留) 及关闭变量编辑浮窗(close_editor)。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("action"),
                    ["properties"] = new JsonObject
                    {
                        ["action"] = new JsonObject { ["type"] = "string", ["description"] = "create | paste_tsv | clear_group | close_editor" },
                        ["groupName"] = new JsonObject { ["type"] = "string", ["description"] = "目标全局分组名（如 G_IO / G_Cyl / G_Axis / (Default)）" },
                        ["tsvText"] = new JsonObject { ["type"] = "string", ["description"] = "paste_tsv 可选：直接传入 Tab 分隔 TSV 文本（自动统一 CRLF 换行）" },
                        ["variables"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["items"] = VarSchema(),
                            ["description"] = "paste_tsv 可选：传入结构化变量列表，自动生成 Ver.12G 标准 9 列 TSV 并粘贴"
                        },
                        ["startRowIndex"] = new JsonObject { ["type"] = "integer", ["default"] = 0, ["description"] = "paste_tsv 起始粘贴行号（0 表示第 1 行）" },
                        ["closeAfter"] = new JsonObject { ["type"] = "boolean", ["default"] = true, ["description"] = "操作完成后是否自动关闭「变量编辑」浮窗" }
                    }
                }),

            ToolSchema(
                "kvs_export_mnemonic",
                "自动触发 KV STUDIO「文件 -> 助记符列表 -> 保存」，导出全工程 UTF-16LE 助记符文件 (.mnm)，并解析返回已导出模块头清单，便于把现场手动修改的 ST 代码反向同步回本地 .st 源码主本。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("outputPath"),
                    ["properties"] = new JsonObject
                    {
                        ["outputPath"] = new JsonObject { ["type"] = "string", ["description"] = "导出 .mnm 文件绝对路径" },
                        ["overwriteExisting"] = new JsonObject { ["type"] = "boolean", ["default"] = true, ["description"] = "若目标文件已存在是否覆盖" }
                    }
                }),

            ToolSchema(
                "kvs_set_module_order",
                "一键调整 KV STUDIO「CPU 系统设定 -> 程序设定 -> 模块的执行顺序设定」中「每次扫描执行型模块」的扫描执行顺序（支持全量排序或仅指定排在最前面的模块子集，未列出的模块保留原相对顺序顺延），自动回读工程树核验结果。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("orderedModules"),
                    ["properties"] = new JsonObject
                    {
                        ["orderedModules"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["items"] = new JsonObject { ["type"] = "string" },
                            ["description"] = "期望排在前面的纯模块名列表（如 [\"Main\", \"PRG_IOMap\", \"PRG_SysCtrl\", \"PRG_St00_ShellMag\", ..., \"PRG_Hmi\", \"PRG_OutMap\"]）"
                        },
                        ["buildAfterReorder"] = new JsonObject
                        {
                            ["type"] = "boolean",
                            ["default"] = false,
                            ["description"] = "调整顺序并校验通过后是否自动触发转换编译(Ctrl+F9)"
                        }
                    }
                }),

            ToolSchema(
                "kvs_manage_ethercat",
                "通过 KV STUDIO 工程树「单元配置 -> [0] KV-X... -> EtherCAT」右键菜单一键导入或导出 EtherCAT/运动设定 XML 文件（如 axis.xml），自动处理文件对话框与确认/覆盖提示。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("action", "filePath"),
                    ["properties"] = new JsonObject
                    {
                        ["action"] = new JsonObject { ["type"] = "string", ["description"] = "import | export" },
                        ["filePath"] = new JsonObject { ["type"] = "string", ["description"] = "EtherCAT/运动设定 XML 文件绝对路径（如 D:\\projects\\ethercat_axis.xml）" },
                        ["overwriteExisting"] = new JsonObject { ["type"] = "boolean", ["default"] = true, ["description"] = "遇覆盖确认弹窗或已有导出文件时是否自动覆盖" },
                        ["timeoutSeconds"] = new JsonObject { ["type"] = "integer", ["default"] = 30, ["description"] = "等待导入/导出完成的超时时间（秒）" }
                    }
                }),

            ToolSchema(
                "kvs_rename_axes",
                "批量修改 KV STUDIO「单元配置 -> [0] KV-X... -> 运动设定 -> 轴设定」下指定轴号的名称（通过右键「属性(P)」打开 AxisPropertyForm 写入 _axisNameTextBox 并点 OK，支持中文/英文/数字/下划线并回读工程树核验）。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("axes"),
                    ["properties"] = new JsonObject
                    {
                        ["axes"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["description"] = "待重命名的轴列表，每项包含 axisNo(轴号 1..N) 和 name(新轴名称)",
                            ["items"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["required"] = new JsonArray("axisNo", "name"),
                                ["properties"] = new JsonObject
                                {
                                    ["axisNo"] = new JsonObject { ["type"] = "integer", ["description"] = "轴号（1..64）" },
                                    ["name"] = new JsonObject { ["type"] = "string", ["description"] = "新轴名称（如 ST14_拨叉横移）" }
                                }
                            }
                        }
                    }
                }),

            ToolSchema(
                "kvs_create_datatype",
                "通过 KV STUDIO 工程树「数据类型」右键「新建(R)...」一键新建联合体(union)或结构体(struct)并逐格剪贴板写入成员（免疫中文输入法，突破 IEC 61131-10 XML 不支持联合体的限制）。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("kind", "name", "members"),
                    ["properties"] = new JsonObject
                    {
                        ["kind"] = new JsonObject { ["type"] = "string", ["description"] = "union(联合体) | struct(结构体)" },
                        ["name"] = new JsonObject { ["type"] = "string", ["description"] = "数据类型名称（如 uni_UINT_BOOL / uni_DINT_INT_BOOL / uni_UDINT_BOOL）" },
                        ["comment"] = new JsonObject { ["type"] = "string", ["description"] = "可选注释（如 联合体UINT / 联合体DINT / 联合体UDINT）" },
                        ["members"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["description"] = "成员定义列表，每项含 name、dataType、可选 comment",
                            ["items"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["required"] = new JsonArray("name", "dataType"),
                                ["properties"] = new JsonObject
                                {
                                    ["name"] = new JsonObject { ["type"] = "string" },
                                    ["dataType"] = new JsonObject { ["type"] = "string" },
                                    ["comment"] = new JsonObject { ["type"] = "string" }
                                }
                            }
                        }
                    }
                })
        };

        return new JsonObject { ["tools"] = tools };
    }

    private JsonObject HandleToolsCall(JsonObject? @params)
    {
        var name = @params?["name"]?.GetValue<string>() ?? "";
        var args = @params?["arguments"]?.AsObject() ?? new JsonObject();

        object resultObj;
        bool isError = false;
        try
        {
            resultObj = name switch
            {
                "kvs_get_project_info" => _driver.GetProjectInfo(),
                "kvs_generate_iec_xml" => CallGenerateXml(args),
                "kvs_import_iec_xml" => _driver.ImportIecXml(
                    args["xmlFilePath"]!.GetValue<string>(),
                    args["overwriteExisting"]?.GetValue<bool>() ?? true,
                    args["validateXsd"]?.GetValue<bool>() ?? true),
                "kvs_generate_and_import" => CallGenerateAndImport(args),
                "kvs_build_and_get_output" => _driver.BuildAndGetOutput(
                    args["timeoutSeconds"]?.GetValue<int>() ?? 30),
                "kvs_generate_variables_tsv" => CallGenerateVariablesTsv(args),
                "kvs_save_project" => _driver.SaveProject(),
                "kvs_toggle_simulator" => _driver.ToggleSimulator(args["start"]!.GetValue<bool>()),
                "kvs_inspect_dialogs" => _driver.InspectOpenDialogs(),
                "kvs_screenshot" => _driver.CaptureScreenshot(
                    args["outputPath"]?.GetValue<string>(),
                    args["target"]?.GetValue<string>() ?? "main",
                    args["bringToFront"]?.GetValue<bool>() ?? true),
                "kvs_dump_ui_tree" => _driver.DumpUiTree(
                    args["target"]?.GetValue<string>() ?? "auto",
                    args["automationId"]?.GetValue<string>(),
                    args["nameContains"]?.GetValue<string>(),
                    args["maxDepth"]?.GetValue<int>() ?? 6,
                    args["maxNodes"]?.GetValue<int>() ?? 200),
                "kvs_ui_action" => _driver.PerformUiAction(
                    args["action"]!.GetValue<string>(),
                    args["x"]?.GetValue<int>(),
                    args["y"]?.GetValue<int>(),
                    args["relativeToWindow"]?.GetValue<bool>() ?? false,
                    args["keys"]?.GetValue<string>(),
                    args["text"]?.GetValue<string>(),
                    args["scrollDelta"]?.GetValue<int>() ?? -360,
                    args["delayMs"]?.GetValue<int>() ?? 250),
                "kvs_delete_items" => CallDeleteItems(args),
                "kvs_manage_var_group" => CallManageVarGroup(args),
                "kvs_export_mnemonic" => _driver.ExportMnemonic(
                    args["outputPath"]!.GetValue<string>(),
                    args["overwriteExisting"]?.GetValue<bool>() ?? true),
                "kvs_set_module_order" => CallSetModuleOrder(args),
                "kvs_manage_ethercat" => _driver.ManageEtherCatConfig(
                    args["action"]!.GetValue<string>(),
                    args["filePath"]!.GetValue<string>(),
                    args["overwriteExisting"]?.GetValue<bool>() ?? true,
                    args["timeoutSeconds"]?.GetValue<int>() ?? 30),
                "kvs_rename_axes" => CallRenameAxes(args),
                "kvs_create_datatype" => CallCreateDataType(args),
                _ => throw new NotSupportedException($"Unknown tool: {name}")
            };
        }
        catch (Exception ex)
        {
            isError = true;
            resultObj = new { success = false, error = ex.Message };
        }

        var text = JsonSerializer.Serialize(resultObj, PrettyOpts);
        return new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = text
                }
            },
            ["isError"] = isError
        };
    }

    private static (IecProjectPayload Payload, StSourceParser.ParseSummary? ParsedSummary) ResolvePayloadFromArgs(JsonObject args)
    {
        var stPaths = args["stFilePaths"] is JsonArray pathArr
            ? pathArr.Select(n => n?.GetValue<string>() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
            : new List<string>();

        IecProjectPayload? jsonPayload = null;
        if (args["payload"] is JsonObject payloadObj)
        {
            jsonPayload = JsonSerializer.Deserialize<IecProjectPayload>(payloadObj.ToJsonString(), JsonOpts)
                          ?? throw new InvalidOperationException("无法解析 payload 参数");
        }

        if (stPaths.Count == 0 && jsonPayload is null)
            throw new ArgumentException("必须提供 stFilePaths 或 payload 参数之一。");

        if (stPaths.Count == 0)
            return (jsonPayload!, null);

        var projectName = args["projectName"]?.GetValue<string>()
                          ?? jsonPayload?.ProjectName
                          ?? "AiGenerated";
        var embedHeader = args["embedHeaderComment"]?.GetValue<bool>() ?? true;
        var includeGlobals = args["includeGlobalVars"]?.GetValue<bool>() ?? false;

        var (stPayload, summary) = StSourceParser.ParseFiles(
            stPaths,
            new StSourceParser.ParseOptions(projectName, embedHeader, includeGlobals));

        var merged = StSourceParser.MergePayloads(stPayload, jsonPayload);
        return (merged, summary);
    }

    private static object CallGenerateXml(JsonObject args)
    {
        var outputPath = Path.GetFullPath(args["outputPath"]!.GetValue<string>());
        var (payload, parsedSummary) = ResolvePayloadFromArgs(args);

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var doc = IecXmlGenerator.BuildDocument(payload);
        doc.Save(outputPath);

        var (isValid, errors) = IecXmlGenerator.ValidateXmlFile(outputPath);
        return new
        {
            success = isValid,
            outputPath,
            xsdValid = isValid,
            xsdErrors = errors,
            parsedSummary
        };
    }

    private object CallGenerateAndImport(JsonObject args)
    {
        var outputPath = args["outputPath"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            outputPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "kvstudio-mcp",
                $"import_{DateTime.Now:yyyyMMdd_HHmmss}.xml");
        }
        outputPath = Path.GetFullPath(outputPath);

        var (payload, parsedSummary) = ResolvePayloadFromArgs(args);

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var doc = IecXmlGenerator.BuildDocument(payload);
        doc.Save(outputPath);

        var (isValid, errors) = IecXmlGenerator.ValidateXmlFile(outputPath);
        if (!isValid)
        {
            return new { success = false, stage = "xsd_validate", outputPath, xsdErrors = errors, parsedSummary };
        }

        var overwrite = args["overwriteExisting"]?.GetValue<bool>() ?? true;
        var importRes = _driver.ImportIecXml(outputPath, overwrite, validateXsd: false);

        var importJson = JsonSerializer.SerializeToNode(importRes, JsonOpts)?.AsObject();
        var importOk = importJson?["success"]?.GetValue<bool>() ?? false;
        if (!importOk)
        {
            return new
            {
                success = false,
                stage = "import",
                xmlFilePath = outputPath,
                parsedSummary,
                importResult = importRes
            };
        }

        var buildAfter = args["buildAfterImport"]?.GetValue<bool>() ?? true;
        BuildResult? buildRes = null;
        if (buildAfter)
        {
            buildRes = _driver.BuildAndGetOutput();
        }

        return new
        {
            success = buildRes is null ? true : buildRes.Passed,
            xmlFilePath = outputPath,
            parsedSummary,
            importResult = importRes,
            buildResult = buildRes
        };
    }

    private object CallGenerateVariablesTsv(JsonObject args)
    {
        var vars = JsonSerializer.Deserialize<List<IecVarDef>>(args["variables"]!.ToJsonString(), JsonOpts)
                   ?? new List<IecVarDef>();
        var groupName = args["moduleName"]?.GetValue<string>() ?? "(Default)";
        var includeHeader = args["includeHeader"]?.GetValue<bool>() ?? false;
        var includeGroupColumn = args["includeGroupColumn"]?.GetValue<bool>() ?? false;
        var tsv = IecXmlGenerator.GenerateVariablesTsv(vars, groupName, includeHeader, includeGroupColumn);

        var outputPath = args["outputPath"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            outputPath = Path.GetFullPath(outputPath);
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            File.WriteAllText(outputPath, tsv, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        var copy = args["copyToClipboard"]?.GetValue<bool>() ?? true;
        if (copy) _driver.SetClipboardText(tsv);

        return new
        {
            success = true,
            count = vars.Count,
            outputPath,
            copiedToClipboard = copy,
            preview = tsv
        };
    }

    private object CallDeleteItems(JsonObject args)
    {
        static List<string>? ReadStrList(JsonObject obj, string key) =>
            obj[key] is JsonArray arr
                ? arr.Select(n => n?.GetValue<string>() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
                : null;

        return _driver.DeleteProjectItems(
            ReadStrList(args, "programs"),
            ReadStrList(args, "functionBlocks"),
            ReadStrList(args, "structs"),
            ReadStrList(args, "varGroups"),
            args["buildAfterDelete"]?.GetValue<bool>() ?? false);
    }

    private object CallManageVarGroup(JsonObject args)
    {
        var action = args["action"]!.GetValue<string>();
        var groupName = args["groupName"]?.GetValue<string>() ?? "";
        var tsvText = args["tsvText"]?.GetValue<string>();
        List<IecVarDef>? vars = null;
        if (args["variables"] is JsonArray varArr)
        {
            vars = JsonSerializer.Deserialize<List<IecVarDef>>(varArr.ToJsonString(), JsonOpts);
        }
        var startRowIndex = args["startRowIndex"]?.GetValue<int>() ?? 0;
        var closeAfter = args["closeAfter"]?.GetValue<bool>() ?? true;

        return _driver.ManageVarGroup(action, groupName, tsvText, vars, startRowIndex, closeAfter);
    }

    private object CallSetModuleOrder(JsonObject args)
    {
        var modules = args["orderedModules"] is JsonArray arr
            ? arr.Select(n => n?.GetValue<string>() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
            : new List<string>();
        var buildAfter = args["buildAfterReorder"]?.GetValue<bool>() ?? false;
        return _driver.SetModuleExecutionOrder(modules, buildAfter);
    }

    private object CallRenameAxes(JsonObject args)
    {
        var list = new List<(int AxisNo, string NewName)>();
        if (args["axes"] is JsonArray arr)
        {
            foreach (var node in arr)
            {
                if (node is not JsonObject obj) continue;
                var axisNo = obj["axisNo"]?.GetValue<int>() ?? 0;
                var name = obj["name"]?.GetValue<string>() ?? "";
                list.Add((axisNo, name));
            }
        }
        return _driver.RenameMotionAxes(list);
    }

    private object CallCreateDataType(JsonObject args)
    {
        var kind = args["kind"]!.GetValue<string>();
        var name = args["name"]!.GetValue<string>();
        var comment = args["comment"]?.GetValue<string>();
        var members = new List<(string Name, string DataType, string? Comment)>();
        if (args["members"] is JsonArray arr)
        {
            foreach (var node in arr)
            {
                if (node is not JsonObject obj) continue;
                var mName = obj["name"]?.GetValue<string>() ?? "";
                var mType = obj["dataType"]?.GetValue<string>() ?? "";
                var mCmt = obj["comment"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(mName) && !string.IsNullOrWhiteSpace(mType))
                    members.Add((mName, mType, mCmt));
            }
        }
        return _driver.CreateDataType(kind, name, comment, members);
    }

    private static JsonObject ToolSchema(string name, string description, JsonObject inputSchema) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = inputSchema
    };

    private static JsonObject VarSchema() => new()
    {
        ["type"] = "object",
        ["required"] = new JsonArray("name", "dataType"),
        ["properties"] = new JsonObject
        {
            ["name"] = new JsonObject { ["type"] = "string" },
            ["dataType"] = new JsonObject { ["type"] = "string", ["description"] = "如 BOOL/INT/DINT/REAL/TIME/STRING/自定义结构体/ARRAY[0..9] OF INT" },
            ["initialValue"] = new JsonObject { ["type"] = "string" },
            ["comment"] = new JsonObject { ["type"] = "string" },
            ["retain"] = new JsonObject { ["type"] = "boolean" },
            ["constant"] = new JsonObject { ["type"] = "boolean" },
            ["assignedDevice"] = new JsonObject { ["type"] = "string" }
        }
    };

    private static JsonObject PayloadSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["projectName"] = new JsonObject { ["type"] = "string" },
            ["structs"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("name", "members"),
                    ["properties"] = new JsonObject
                    {
                        ["name"] = new JsonObject { ["type"] = "string" },
                        ["comment"] = new JsonObject { ["type"] = "string" },
                        ["members"] = new JsonObject { ["type"] = "array", ["items"] = VarSchema() }
                    }
                }
            },
            ["functionBlocks"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("name", "stCode"),
                    ["properties"] = new JsonObject
                    {
                        ["name"] = new JsonObject { ["type"] = "string" },
                        ["comment"] = new JsonObject { ["type"] = "string" },
                        ["inputVars"] = new JsonObject { ["type"] = "array", ["items"] = VarSchema() },
                        ["outputVars"] = new JsonObject { ["type"] = "array", ["items"] = VarSchema() },
                        ["inoutVars"] = new JsonObject { ["type"] = "array", ["items"] = VarSchema() },
                        ["localVars"] = new JsonObject { ["type"] = "array", ["items"] = VarSchema() },
                        ["stCode"] = new JsonObject { ["type"] = "string" }
                    }
                }
            },
            ["functions"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("name", "returnType", "stCode"),
                    ["properties"] = new JsonObject
                    {
                        ["name"] = new JsonObject { ["type"] = "string" },
                        ["returnType"] = new JsonObject { ["type"] = "string" },
                        ["comment"] = new JsonObject { ["type"] = "string" },
                        ["inputVars"] = new JsonObject { ["type"] = "array", ["items"] = VarSchema() },
                        ["outputVars"] = new JsonObject { ["type"] = "array", ["items"] = VarSchema() },
                        ["inoutVars"] = new JsonObject { ["type"] = "array", ["items"] = VarSchema() },
                        ["localVars"] = new JsonObject { ["type"] = "array", ["items"] = VarSchema() },
                        ["stCode"] = new JsonObject { ["type"] = "string" }
                    }
                }
            },
            ["programs"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("name", "stCode"),
                    ["properties"] = new JsonObject
                    {
                        ["name"] = new JsonObject { ["type"] = "string" },
                        ["comment"] = new JsonObject { ["type"] = "string" },
                        ["localVars"] = new JsonObject { ["type"] = "array", ["items"] = VarSchema() },
                        ["globalVars"] = new JsonObject { ["type"] = "array", ["items"] = VarSchema() },
                        ["stCode"] = new JsonObject { ["type"] = "string" }
                    }
                }
            },
            ["globalVars"] = new JsonObject { ["type"] = "array", ["items"] = VarSchema() }
        }
    };
}
