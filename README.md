# kvstudio-mcp

**Local MCP Server for KEYENCE KV STUDIO (KV-X Series) — AI-Native PLC Programming Automation**  
**基恩士 KV STUDIO（KV-X 系列）本地 MCP Server —— 面向非标自动化与电气工程师的 AI 闭环 PLC 编程工具**

> **Zero proprietary `.kpr` binary patching · Official IEC 61131-10 XML + XSD validation · Full compile-error feedback loop · Native Union / Variable Group / Module Order / EtherCAT / Axis Rename automation.**

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%20(.NET%2010)-0078D6.svg)](#环境要求)
[![Target PLC](https://img.shields.io/badge/PLC-KEYENCE%20KV--X%20(Ver.12G%20%2F%20Ver.13G)-26C281.svg)](#支持软件版本)
[![Gitee Mirror](https://img.shields.io/badge/中国大陆镜像-Gitee%20极速下载-C71D23.svg)](https://gitee.com/hanlele888/kvstudio-mcp)

---

## 项目简介 / Overview

`kvstudio-mcp` 是一个基于 **Model Context Protocol (MCP)** 的 Windows 本地服务（纯 C# / `.NET 10`，**零第三方 NuGet 依赖**），让 Claude / Gemini / Antigravity / Cursor 等 AI 助手能够直接操作 **KEYENCE KV STUDIO（Ver.12G / Ver.13G，KV-X 系列）**，形成「**生成 ST / FB / 结构体 → XSD 预检 → 官方 XML 导入 → 自动编译（`Ctrl+F9`）→ 抓取结构化报错行号 → AI 自动修错直至 0 Error**」的完整编程闭环：

- **绝不篡改私有二进制工程文件**：全部程序与类型严格通过 KV STUDIO 官方 **`文件 → 导入 → IEC 61131-10 XML 导入`** 通道写入，导入前自动使用官方 `IEC61131_10_Ed1_0.xsd` 预校验，并内置 KV-X 专属 **`EN(0)` / `ENO(1)` 槽位自动对齐**。
- **攻克 IEC XML 的天然盲区**：针对 IEC 61131-10 XML 不支持 **联合体（`UNION`）**、**自定义全局变量分组**、**模块执行顺序**、**EtherCAT XML 导入导出**、**运动轴批量重命名** 及 **安全删除冗余对象** 等痛点，全部提供了经过 Ver.12G / Ver.13G 实机验证的零像素 UIA/Win32 自动化工具。
- **支持现场修改反向同步**：内置 `kvs_export_mnemonic`，自动触发 `助记符列表 → 保存` 导出 UTF-16LE `.mnm` 文件，方便与本地 Git `.st` 主本做 Diff 合并，不丢现场调试改动。
- **与开源兄弟项目联动**：可与威纶通触摸屏 MCP 工具 [weintek-mcp](https://github.com/hanlele888/weintek-mcp) 配合，实现「KV-X PLC 编程 → 导出符号表 → 威纶通 HMI 批量出图与报警导入」全栈 AI 自动化。

---

## 一句话让 AI 自动安装并接管 KV STUDIO

如果你使用 **Antigravity / Cursor / Claude Code / Windsurf / Cline / Codex** 等支持本地终端与 MCP 的 AI 客户端，直接复制下面这段话发给你的 AI，它会自动下载/编译、写入 MCP 配置并学习全部 KV-X 规范：

```text
请帮我自动安装并配置开源的基恩士 KV STUDIO (KV-X) MCP 工具：
- 中国大陆极速镜像 (Gitee)：https://gitee.com/hanlele888/kvstudio-mcp
- GitHub 主仓库：https://github.com/hanlele888/kvstudio-mcp

请按以下步骤自主完成，遇到需要我重载 MCP 或打开软件时再提示我：
1. 优先从 Gitee 镜像（或 GitHub Releases）下载最新版压缩包并解压到 D:\tools\kvstudio-mcp（本机已有 .NET 10 Desktop Runtime 时优先下 ~200KB 的 lite.zip，无运行时则下 standalone.zip；若偏好源码编译则直接 git clone https://gitee.com/hanlele888/kvstudio-mcp.git 并执行 dotnet build src\KvStudioMcp\KvStudioMcp.csproj -c Release -o dist）；
2. 运行 KvStudioMcp.exe --cli selftest 确认离线 XML 生成、XSD 校验与报错解析器全部通过；
3. 将 KvStudioMcp.exe 注册到当前 AI 客户端的 MCP 配置文件（确保同级目录存在 IEC61131_10_Ed1_0.xsd）；
4. 仔细阅读仓库里的 README.md 与 docs/KV_X_GUIDE.md，严格遵循 KV-X 规范（绝不直接改 .kpr、XML 不放全局变量改走自定义分组 TSV、ST 调用 FB 输出参数用 =>、支持 EN/ENO 自动对齐、先建联合体三件套）；
5. 提示我重载 MCP 并打开 KV STUDIO 工程后，先调用 kvs_get_project_info 确认连接成功，随后听我指令开始自动编写 ST 程序与编译调试。
```

**装好后首句测试指令示例**：

```text
先调用 kvs_get_project_info 读取我当前打开的 KV STUDIO 工程信息，然后帮我用 kvs_generate_and_import 生成并导入一个通用的双电磁阀气缸功能块 FB_CylDemo 和测试程序 PRG_CylDemo（带防抖与动作超时报警），自动转换编译并确认 0 Error。
```

---

## 架构原理

```mermaid
flowchart LR
    AI["AI 客户端 (Antigravity / Claude / Cursor)"] <-->|"MCP (Stdio JSON-RPC)"| MCP["KvStudioMcp.exe (.NET 10)"]
    MCP --> XML["IecXmlGenerator & StSourceParser\nIEC 61131-10 XML + XSD 校验"]
    MCP --> UIA["KvsUiaDriver\nMTA UIA TreeWalker + Win32 原生直控"]
    MCP --> PARSER["OutputParser\n编译日志结构化报错行号解析"]
    XML -->|"官方 IEC XML 导入"| KVS["KEYENCE KV STUDIO (Ver.12G / 13G)"]
    UIA -->|"变量分组 / 联合体 / 模块序 / 轴重命名 / EtherCAT"| KVS
    KVS -->|"Ctrl+F9 转换日志 / .mnm 助记符回传"| PARSER
```

---

## 支持软件版本

- **KEYENCE KV STUDIO Ver.12G / Ver.13G（KV-X 系列，如 KV-X530 / KV-X550 / KV-X310 等）**
  - 已同时适配 Ver.12G（独立变量浮窗、默认组 `(Default)`）与 Ver.13G（内嵌停靠式变量编辑页、默认组 `(Default) 用户全局`、冷编译延时等待）。
  - 推荐使用中文版界面（部分 Win32 弹窗与菜单文本按简体中文 KV STUDIO 实机校准）。

---

## MCP 工具清单（19 个工具）

| 分类 | 工具名 | 功能说明 |
| :--- | :--- | :--- |
| **工程与编译闭环** | `kvs_get_project_info` | 读取当前工程标题、PLC 型号、状态栏与完整工程树（程序 / FB / 结构体 / 轴 / 变量组） |
| | `kvs_generate_iec_xml` | 离线生成标准 IEC 61131-10 XML（自动对齐 `EN(0)/ENO(1)` 槽位）并做 XSD 预校验 |
| | `kvs_import_iec_xml` | 自动触发官方「文件 → 导入 → IEC 61131-10 XML 导入」并处理重名覆盖与结果弹窗 |
| | `kvs_generate_and_import` | **核心一键闭环**：生成 XML → XSD 校验 → 导入 → `Ctrl+F9` 转换编译 → 返回结构化报错 |
| | `kvs_build_and_get_output` | 触发 `Ctrl+F9` 编译、自动关闭结果弹窗、抓取输出日志并解析模块名/ST 行号/错误码 |
| | `kvs_save_project` | 保存当前 KV STUDIO 工程（`Ctrl+S`） |
| | `kvs_toggle_simulator` | 一键启动/停止内置 PLC 模拟器（`Ctrl+F2` / `Ctrl+F1`） |
| **变量、类型与对象管理** | `kvs_generate_variables_tsv` | 生成 Ver.12G/13G 全局变量表精确 9 列 TSV（纯 `\r\n` 换行，支持软元件分配与保持属性） |
| | `kvs_manage_var_group` | 一键新建自定义全局变量分组（`create`）、批量粘贴主体 TSV（`paste_tsv`）、清空组（`clear_group`） |
| | `kvs_create_datatype` | 突破 XML 限制：在工程树直接新建 **联合体（`UNION`）** 或结构体并逐格剪贴板填入成员 |
| | `kvs_delete_items` | 按依赖反序安全删除冗余程序 / FB / 结构体 / 变量组（内置保护白名单） |
| | `kvs_export_mnemonic` | 自动触发「助记符列表 → 保存」导出 UTF-16LE `.mnm` 文件，支持现场代码反向 Diff 同步 |
| **硬件与执行序** | `kvs_set_module_order` | 打开 `CPU 系统设定 → 模块执行顺序`，键盘流零滚动误差重排模块扫描顺序并核验 |
| | `kvs_manage_ethercat` | 右击工程树 `EtherCAT` 节点一键导入/导出 EtherCAT 运动设定 XML 并处理连锁弹窗 |
| | `kvs_rename_axes` | 批量重命名运动轴（先左键选中再右击属性，强校验轴号 `_numericUpDownAxisNumber` 防串改） |
| **诊断与底层兜底** | `kvs_inspect_dialogs` | 枚举当前 KV STUDIO 进程所有打开的模态/非模态弹窗及子控件文本 |
| | `kvs_screenshot` | 截取 KV STUDIO 主窗口或指定弹窗 PNG 截图用于视觉复核 |
| | `kvs_dump_ui_tree` | 有限深度 MTA UIA 控件树诊断转储 |
| | `kvs_ui_action` | 底层 UIA/Win32 点击、输入与快捷键兜底 |

---

## 快速上手（3 分钟跑通）

### 环境要求
- Windows 10 / 11 (x64)
- 已安装 **KEYENCE KV STUDIO Ver.12G / Ver.13G**（仅运行 `--cli selftest` 离线自检无需安装 KV STUDIO）
- 若从源码编译：安装 [.NET 10 SDK](https://dotnet.microsoft.com/)（直接下载预编译包则无需 SDK）

### 1. 下载预编译包或从源码编译

- **中国大陆高速下载（Gitee 镜像）**：https://gitee.com/hanlele888/kvstudio-mcp/releases
- **GitHub Releases**：https://github.com/hanlele888/kvstudio-mcp/releases
  - `kvstudio-mcp-v*-win-x64-lite.zip`（**约 200KB，推荐**，秒下；需本机已装 [.NET 10 Windows Desktop Runtime](https://dotnet.microsoft.com/)）
  - `kvstudio-mcp-v*-win-x64-standalone.zip`（免运行时独立全量包，适合离线工控机解压即用）

或直接从源码编译（中国大陆推荐克隆 Gitee 镜像）：
```powershell
# 中国大陆推荐 Gitee 极速克隆（海外可使用 https://github.com/hanlele888/kvstudio-mcp.git）
git clone https://gitee.com/hanlele888/kvstudio-mcp.git
cd kvstudio-mcp
dotnet build src\KvStudioMcp\KvStudioMcp.csproj -c Release -o dist
```
编译完成后，`dist\KvStudioMcp.exe` 与 `dist\IEC61131_10_Ed1_0.xsd` 会自动就位。

### 2. 运行 5 秒离线自检（无需打开 KV STUDIO）

```powershell
.\dist\KvStudioMcp.exe --cli selftest
```
若返回 `"selfTestPassed": true` 与 `"xsdValid": true`，即证明本地 XML 生成器、官方 XSD 校验器及编译报错解析器全部就绪。

### 3. 配置到你的 AI 客户端（Antigravity / Claude Desktop / Cursor）

在 MCP 配置文件（参考 [examples/mcp_config.example.json](examples/mcp_config.example.json)）中添加：
```json
{
  "mcpServers": {
    "kvstudio-mcp": {
      "command": "D:\\path\\to\\kvstudio-mcp\\dist\\KvStudioMcp.exe",
      "args": []
    }
  }
}
```
可选环境变量：
- `KVSTUDIO_XSD_PATH`：自定义 `IEC61131_10_Ed1_0.xsd` 绝对路径（默认自动在可执行文件同级目录定位）

---

## 命令行调试模式 (`--cli`)

```powershell
# 离线自检（生成演示 XML + XSD 校验 + 编译报错解析）
.\dist\KvStudioMcp.exe --cli selftest

# 离线生成演示 XML（结构体 + 气缸 FB + 主程序）
.\dist\KvStudioMcp.exe --cli gen-demo out_demo.xml

# 直接解析本地 .st 源码文件，打包生成 XML、导入 KV STUDIO 并自动编译
.\dist\KvStudioMcp.exe --cli import-st out_cyl.xml examples\demo_cylinder.st

# 读取当前打开的 KV STUDIO 工程树
.\dist\KvStudioMcp.exe --cli info

# 触发转换编译并输出结构化诊断 JSON
.\dist\KvStudioMcp.exe --cli build

# 导入/导出 EtherCAT 运动设定 XML
.\dist\KvStudioMcp.exe --cli ethercat import D:\projects\ethercat_axis.xml
```

更多 KV-X 工程化两层分离规范、联合体三件套、`EN/ENO` 槽位铁律、TSV 两步粘贴法及 Ver.13G UIA 实机避坑经验，请查阅 [docs/KV_X_GUIDE.md](docs/KV_X_GUIDE.md)。

---

## 重要免责声明 / Disclaimer

- 本项目为社区独立开源工具，与 **基恩士（KEYENCE Corporation）** 无任何官方隶属、赞助或背书关系。
- 本工具仅通过 KV STUDIO 官方公开的 IEC 61131-10 XML 导入、助记符列表与桌面用户界面交互，不包含或分发任何第三方商业软件文件。
- **工业安全红线**：工业自动化设备涉及人身与财产安全。通过本工具及 AI 生成的任何 PLC 程序、运动控制逻辑、安全联锁与总线配置，**必须由具备资质的电气工程师经过完整的仿真验证、代码审查、急停/安全回路实测与现场低速空载试运行后，方可投入实际生产设备运行**。作者不对任何因未经充分验证直接上线导致的设备损坏、停产或人身安全事故承担责任。

---

## Author & License

- Author: **wind.han** ([@hanlele888](https://github.com/hanlele888))
- Related Project: [weintek-mcp](https://github.com/hanlele888/weintek-mcp)（威纶通 EasyBuilder Pro 本地 AI 组态 MCP 工具）
- License: [MIT License](LICENSE)
