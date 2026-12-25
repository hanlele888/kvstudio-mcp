# KV-X + IEC 61131-10 XML 工程规范与 UIA 自动化避坑指南

> **验证环境**：KEYENCE KV STUDIO Ver.12G / Ver.13G（KV-X 系列）

---

## 1. KV-X + IEC 61131-10 XML 硬性规范

### 1.1 `EN` / `ENO` 槽位对齐规则
- KV-X 导入 IEC 61131-10 XML 时，固定把功能块（FB）/ 函数（FUN）的 `orderWithinParamSet="0"` 映射为 `EN`，`orderWithinParamSet="1"` 映射为 `ENO`。
- `IecXmlGenerator.cs` 已自动补齐 `EN(0)` 和 `ENO(1)`，业务输入/输出参数自动从槽位 `2` 起顺延，调用 `kvs_generate_and_import` 时**无需手动声明 `EN`/`ENO`**。
- **ST 语法红线**：调用 FB 的输出参数必须使用 `=>`（例如 `o_bInPos => bCyl1InPos`），不可用 `:=`（否则报 `[错误 1320]`）。

### 1.2 类型/逻辑层与全局变量「两层分离」
- **类型与逻辑层（走 IEC XML）**：结构体（`types/*.st`）、功能块（`fbs/*.st`）、程序模块（`prgs/*.st`）全部通过 IEC 61131-10 XML 导入 KV STUDIO，**XML 中 `<GlobalVars>` 建议留空**（因为 IEC XML 无组名属性，导入后会全部堆进 `(Default)`）。
- **全局变量层（走自定义分组 TSV）**：按模块建立自定义全局变量组（如 `G_Bus`、`G_IO`、`G_Sys`、`G_Cyl`、`G_Hmi`、`G_Alarm`），1 组对应 1 份 `globals/<组名>.tsv`，通过 `kvs_manage_var_group` 一键建组与粘贴。

---

## 2. 全局变量表 TSV 与「两步粘贴法」

### 2.1 Ver.12G / Ver.13G 全局表精确列序
`群组名 | 变量名 | 数据类型 | 分配目标 | 值 | 保持 | 常数 | OPC UA | 文件导出 | 注释 1`

`kvs_generate_variables_tsv` 默认从 `变量名` 列起生成 9 列，使用纯 `\r\n`（CRLF）换行，可直接贴进目标分组表。

### 2.2 结构体 / 数组全局变量「两步粘贴法」
KV STUDIO 展开结构体/数组后整块粘贴易触发报错，实机验证 100% 零报错流程：
1. **第 1 步（建主体）**：只粘贴主体行（变量名、结构体/数组类型、分配目标、初始值、保持、常数、OPC UA、文件导出、主体注释），自动生成合法展开树；
2. **第 2 步（填专属注释）**：展开树节点 `▸` 后，仅选中第一个子成员或数组元素的 `注释 1` 单元格，粘贴单列纯注释（`\r\n` 分隔），即可写入黑色实例级专属注释。

### 2.3 KV STUDIO 变量表实机避坑铁律
- **注释严禁英文逗号 `,`**：会导致 KV STUDIO 跳过整格粘贴，统一改用中文顿号 `、` 或斜杠 `/`；
- **多行剪贴板必须纯 `\r\n`（CRLF）**：Python 在 Windows 写入 TSV 时须用 `newline=""` 防止变成 `\r\r\n`；
- **跨组迁移先删后贴**：变量跨组迁移必须先清空旧组再贴新组，防止同名冲突被自动重命名为 `*_Copy1`；
- **在线监控数组下标**：在 ST 代码中，工位数组访问建议用字面量下标（如 `g_arrSt[0].uiRunStep`），避免用常量变量下标导致 KV STUDIO 在线监控不显示成员实时值。

---

## 3. 联合体标准三件套（`kvs_create_datatype`）

IEC 61131-10 XML 不支持联合体（`UNION`），每个新项目启动时建议先通过 `kvs_create_datatype(kind="union", ...)` 建立 3 个通用联合体，实现零位掩码直赋 IO 与 HMI 全点位监控：

| 联合体名称 | 字长 | 成员定义 | 用途 |
| :--- | :---: | :--- | :--- |
| `uni_UINT_BOOL` | 1 字 | `tUINT : UINT`、`tBOOL : ARRAY[0..15] OF BOOL` | 16 点远程 IO 模块整字映射与单点直赋（`In00.tBOOL[0]`） |
| `uni_DINT_INT_BOOL` | 2 字 | `tDINT : DINT`、`tINT : ARRAY[0..1] OF INT`、`tBOOL : ARRAY[0..31] OF BOOL` | 32 位双字/双整型/32 位状态拆分 |
| `uni_UDINT_BOOL` | 2 字 | `tUDINT : UDINT`、`tBOOL : ARRAY[0..31] OF BOOL` | 32 位无符号状态字位级访问 |

---

## 4. 现场修改反向同步（`.mnm` 助记符通道）

KV STUDIO 不支持直接导出 IEC XML，但支持 **`文件 → 助记符列表 → 保存(S)...`**（UTF-16LE `.mnm` 文本，完整包含全工程所有 PRG/FB 的 `AREA_ST` 代码正文与注释）。
现场手动改完程序后，调用 `kvs_export_mnemonic` 导出 `.mnm` 并与本地 Git `.st` 主本 Diff 合并，即可安全同步回源码库而不丢失现场调试修改。

---

## 5. `KvStudioMcp` Win32 / UIA 架构开发要点

1. **线程模型**：所有 Windows UI Automation 遍历运行在 **MTA 线程**（`RunOnMta`），禁止放在无消息循环 STA 线程；仅 `Clipboard` 读写使用短生命周期 `RunClipboardOnSta`。
2. **避开 `TreeScope.Descendants` 截断**：KV STUDIO 的停靠面板会导致 `FindFirst(TreeScope.Descendants)` 截断，统一使用 `TreeWalker.ControlViewWalker`。
3. **顶层窗口与模态框**：绝不用 `TreeWalker` 遍历桌面 `RootElement`（易被其他软件卡死）；统一使用 Win32 `EnumWindows` 按 PID 锁定窗口，并用 `WM_SETTEXT` / `BM_CLICK` 直控 `#32770` 文件框与确认框。
4. **防 COM 模态死锁**：触发打开模态文件框或编译进度框的菜单/按钮，使用 UIA `BoundingRectangle` 中心异步点击，不可同步调用 `InvokePattern.Invoke()`。
5. **Ver.13G 适配细节**：
   - 默认全局组更名为 `(Default) 用户全局`（已加入防删白名单）；
   - `变量编辑` 默认内嵌为停靠 Tab 页（同时兼容 Ver.12G 独立浮窗）；
   - 冷编译耗时可达 `2~4s`，编译完成等待门槛放宽至 `4000ms`；
   - `.NET SendKeys` 不允许连写 `"^a^v"`，须拆分为两次调用；
   - 轴重命名必须先左键单击选中树节点再右键打开 `属性(P)`，并强校验 `_numericUpDownAxisNumber == axisNo` 防止串改。
