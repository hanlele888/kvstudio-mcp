using System.Text;
using System.Text.RegularExpressions;
using KvStudioMcp.Models;

namespace KvStudioMcp.Services;

/// <summary>
/// 本地 IEC 61131-3 ST 源码文件 (.st) 解析器：
/// 直接将本地 .st 主本（TYPE / FUNCTION_BLOCK / FUNCTION / PROGRAM）毫秒级解析为 IecProjectPayload，
/// 彻底省去大模型重复输出数百行 JSON 的耗时，并完整保留中文注释与变量修饰符。
/// </summary>
public static partial class StSourceParser
{
    public sealed record ParseOptions(
        string ProjectName = "AiGenerated",
        bool EmbedHeaderComment = true,
        bool IncludeGlobalVars = false);

    public sealed record ParseSummary(
        List<string> Files,
        List<string> Structs,
        List<string> FunctionBlocks,
        List<string> Functions,
        List<string> Programs,
        int GlobalVarCount,
        List<string> Warnings);

    private readonly record struct CodeToken(string Text, int Start, int End, bool IsWord);

    private static readonly HashSet<string> VarSectionKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "VAR", "VAR_INPUT", "VAR_OUTPUT", "VAR_IN_OUT", "VAR_TEMP", "VAR_EXTERNAL", "VAR_GLOBAL"
    };

    private static readonly HashSet<string> VarQualifierKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "CONSTANT", "RETAIN", "NON_RETAIN", "PERSISTENT", "PUBLIC", "PRIVATE", "PROTECTED", "INTERNAL"
    };

    [GeneratedRegex(@"^(?:功能块名称|程序名称|函数名称|结构体名称|文件名称)\s*[:：]\s*(.+)$", RegexOptions.Compiled)]
    private static partial Regex HeaderTitleLineRegex();

    [GeneratedRegex(@"^[-=*#\s_~]+$", RegexOptions.Compiled)]
    private static partial Regex SeparatorLineRegex();

    /// <summary>
    /// 从一个或多个本地 .st 文件解析并合并为 IecProjectPayload。
    /// </summary>
    public static (IecProjectPayload Payload, ParseSummary Summary) ParseFiles(
        IEnumerable<string> filePaths,
        ParseOptions? options = null)
    {
        options ??= new ParseOptions();

        var structs = new List<IecStructDef>();
        var fbs = new List<IecFunctionBlockDef>();
        var funcs = new List<IecFunctionDef>();
        var prgs = new List<IecProgramDef>();
        var globals = new List<IecVarDef>();
        var parsedFiles = new List<string>();
        var warnings = new List<string>();

        foreach (var rawPath in filePaths)
        {
            var fullPath = Path.GetFullPath(rawPath);
            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"ST 源码文件不存在: {fullPath}", fullPath);

            var content = File.ReadAllText(fullPath, Encoding.UTF8);
            parsedFiles.Add(fullPath);

            ParseSingleSource(content, fullPath, options, structs, fbs, funcs, prgs, globals, warnings);
        }

        var payload = new IecProjectPayload(
            ProjectName: options.ProjectName,
            Structs: structs.Count > 0 ? structs : null,
            FunctionBlocks: fbs.Count > 0 ? fbs : null,
            Functions: funcs.Count > 0 ? funcs : null,
            Programs: prgs.Count > 0 ? prgs : null,
            GlobalVars: (options.IncludeGlobalVars && globals.Count > 0) ? globals : null);

        var summary = new ParseSummary(
            Files: parsedFiles,
            Structs: structs.Select(s => s.Name).ToList(),
            FunctionBlocks: fbs.Select(f => f.Name).ToList(),
            Functions: funcs.Select(f => f.Name).ToList(),
            Programs: prgs.Select(p => p.Name).ToList(),
            GlobalVarCount: options.IncludeGlobalVars ? globals.Count : 0,
            Warnings: warnings);

        return (payload, summary);
    }

    /// <summary>
    /// 将两个 IecProjectPayload 合并（用于 stFilePaths 与 payload 混合调用场景）。
    /// </summary>
    public static IecProjectPayload MergePayloads(IecProjectPayload primary, IecProjectPayload? secondary)
    {
        if (secondary is null) return primary;

        static List<T>? Combine<T>(List<T>? a, List<T>? b)
        {
            if (a is null or { Count: 0 }) return b;
            if (b is null or { Count: 0 }) return a;
            var merged = new List<T>(a.Count + b.Count);
            merged.AddRange(a);
            merged.AddRange(b);
            return merged;
        }

        var projName = !string.IsNullOrWhiteSpace(secondary.ProjectName) && secondary.ProjectName != "AiGenerated"
            ? secondary.ProjectName
            : primary.ProjectName;

        return new IecProjectPayload(
            ProjectName: projName,
            Structs: Combine(primary.Structs, secondary.Structs),
            FunctionBlocks: Combine(primary.FunctionBlocks, secondary.FunctionBlocks),
            Functions: Combine(primary.Functions, secondary.Functions),
            Programs: Combine(primary.Programs, secondary.Programs),
            GlobalVars: Combine(primary.GlobalVars, secondary.GlobalVars));
    }

    private static void ParseSingleSource(
        string rawSource,
        string sourceLabel,
        ParseOptions options,
        List<IecStructDef> structs,
        List<IecFunctionBlockDef> fbs,
        List<IecFunctionDef> funcs,
        List<IecProgramDef> prgs,
        List<IecVarDef> globals,
        List<string> warnings)
    {
        var source = rawSource.Replace("\r\n", "\n").Replace('\r', '\n');
        var tokens = TokenizeCode(source);
        int i = 0;

        while (i < tokens.Count)
        {
            var kw = tokens[i].Text.ToUpperInvariant();
            if (kw == "TYPE")
            {
                int typeStartPos = tokens[i].Start;
                int endIdx = FindKeyword(tokens, i + 1, "END_TYPE");
                if (endIdx < 0)
                    throw new FormatException($"[{sourceLabel}] 缺少与 TYPE 匹配的 END_TYPE");

                var leadingRaw = ExtractLeadingCommentRaw(source, i > 0 ? tokens[i - 1].End : 0, typeStartPos);
                ParseTypeBlock(source, tokens, i + 1, endIdx, leadingRaw, structs, warnings);
                i = endIdx + 1;
                if (i < tokens.Count && tokens[i].Text == ";") i++;
                continue;
            }

            if (kw is "FUNCTION_BLOCK" or "PROGRAM" or "FUNCTION")
            {
                string endKw = kw switch
                {
                    "FUNCTION_BLOCK" => "END_FUNCTION_BLOCK",
                    "PROGRAM" => "END_PROGRAM",
                    "FUNCTION" => "END_FUNCTION",
                    _ => ""
                };

                int pouStartPos = tokens[i].Start;
                int endIdx = FindKeyword(tokens, i + 1, endKw);
                if (endIdx < 0)
                    throw new FormatException($"[{sourceLabel}] 缺少与 {kw} 匹配的 {endKw}");

                var leadingRaw = ExtractLeadingCommentRaw(source, i > 0 ? tokens[i - 1].End : 0, pouStartPos);
                var docComment = SummarizeHeaderComment(leadingRaw);

                if (i + 1 >= endIdx || !tokens[i + 1].IsWord)
                    throw new FormatException($"[{sourceLabel}] {kw} 后缺少合法标识符名称");

                var pouName = tokens[i + 1].Text;
                int cursor = i + 2;
                string returnType = "";

                if (kw == "FUNCTION")
                {
                    if (cursor < endIdx && tokens[cursor].Text == ":")
                    {
                        cursor++;
                        int retStart = tokens[cursor].Start;
                        // 返回类型直到首个 VAR_* 或主体开始前（通常 1 个标识符，或 ARRAY[...] OF ...）
                        int retEndIdx = cursor;
                        if (tokens[cursor].Text.Equals("ARRAY", StringComparison.OrdinalIgnoreCase))
                        {
                            while (retEndIdx < endIdx && !tokens[retEndIdx].Text.Equals("OF", StringComparison.OrdinalIgnoreCase))
                                retEndIdx++;
                            if (retEndIdx + 1 < endIdx) retEndIdx++;
                        }
                        else if (cursor + 1 < endIdx && tokens[cursor + 1].Text == "[")
                        {
                            // STRING[80]
                            while (retEndIdx < endIdx && tokens[retEndIdx].Text != "]")
                                retEndIdx++;
                        }
                        returnType = source[retStart..tokens[retEndIdx].End].Trim();
                        cursor = retEndIdx + 1;
                    }
                    else
                    {
                        warnings.Add($"[{sourceLabel}] FUNCTION {pouName} 未显式声明返回类型，默认按 BOOL 处理。");
                        returnType = "BOOL";
                    }
                }

                var inputVars = new List<IecVarDef>();
                var outputVars = new List<IecVarDef>();
                var inoutVars = new List<IecVarDef>();
                var localVars = new List<IecVarDef>();
                var tempVars = new List<IecVarDef>();

                // 解析所有连续的 VAR_* 声明区
                int lastHeaderEndPos = tokens[cursor - 1].End;
                while (cursor < endIdx && tokens[cursor].IsWord && VarSectionKeywords.Contains(tokens[cursor].Text))
                {
                    var secKw = tokens[cursor].Text.ToUpperInvariant();
                    int secIdx = cursor + 1;
                    bool isConst = false;
                    bool isRetain = false;

                    while (secIdx < endIdx && tokens[secIdx].IsWord && VarQualifierKeywords.Contains(tokens[secIdx].Text))
                    {
                        var q = tokens[secIdx].Text.ToUpperInvariant();
                        if (q == "CONSTANT") isConst = true;
                        else if (q is "RETAIN" or "PERSISTENT") isRetain = true;
                        secIdx++;
                    }

                    int endVarIdx = FindKeyword(tokens, secIdx, "END_VAR", endIdx);
                    if (endVarIdx < 0)
                        throw new FormatException($"[{sourceLabel}] {kw} {pouName} 的 {secKw} 缺少 END_VAR");

                    int declStartPos = secIdx < endVarIdx ? tokens[secIdx].Start : tokens[endVarIdx].Start;
                    int declEndPos = tokens[endVarIdx].Start;
                    var parsedVars = ParseVarDeclarations(source, declStartPos, declEndPos, isConst, isRetain);

                    switch (secKw)
                    {
                        case "VAR_INPUT":
                            inputVars.AddRange(parsedVars);
                            break;
                        case "VAR_OUTPUT":
                            outputVars.AddRange(parsedVars);
                            break;
                        case "VAR_IN_OUT":
                            inoutVars.AddRange(parsedVars);
                            break;
                        case "VAR_TEMP":
                            tempVars.AddRange(parsedVars);
                            break;
                        case "VAR":
                            localVars.AddRange(parsedVars);
                            break;
                        case "VAR_GLOBAL":
                            if (options.IncludeGlobalVars)
                                globals.AddRange(parsedVars);
                            break;
                        case "VAR_EXTERNAL":
                            // KV-X 全局变量直接引用，不需要导出为局部声明
                            break;
                    }

                    cursor = endVarIdx + 1;
                    lastHeaderEndPos = tokens[endVarIdx].End;
                    if (cursor < endIdx && tokens[cursor].Text == ";")
                    {
                        lastHeaderEndPos = tokens[cursor].End;
                        cursor++;
                    }
                }

                int bodyStartPos = lastHeaderEndPos;
                int bodyEndPos = tokens[endIdx].Start;
                var rawBody = bodyEndPos > bodyStartPos
                    ? source[bodyStartPos..bodyEndPos].Trim('\r', '\n')
                    : string.Empty;

                // 若配置 EmbedHeaderComment=true 且声明前有完整大块头部注释，自动前置到 ST 正文顶部，
                // 保证在 KV STUDIO 打开 ST 编辑器时也能看到完整头部说明、报警代码和排查要点！
                var finalBody = BuildBodyWithOptionalHeader(rawBody, leadingRaw, options.EmbedHeaderComment);

                if (kw == "FUNCTION_BLOCK")
                {
                    var mergedLocals = localVars.Concat(tempVars).ToList();
                    fbs.Add(new IecFunctionBlockDef(
                        Name: pouName,
                        StCode: finalBody,
                        InputVars: inputVars.Count > 0 ? inputVars : null,
                        OutputVars: outputVars.Count > 0 ? outputVars : null,
                        InoutVars: inoutVars.Count > 0 ? inoutVars : null,
                        LocalVars: mergedLocals.Count > 0 ? mergedLocals : null,
                        Comment: docComment));
                }
                else if (kw == "PROGRAM")
                {
                    var mergedLocals = localVars.Concat(tempVars).ToList();
                    prgs.Add(new IecProgramDef(
                        Name: pouName,
                        StCode: finalBody,
                        LocalVars: mergedLocals.Count > 0 ? mergedLocals : null,
                        GlobalVars: null,
                        Comment: docComment));
                }
                else if (kw == "FUNCTION")
                {
                    var mergedTemps = localVars.Concat(tempVars).ToList();
                    funcs.Add(new IecFunctionDef(
                        Name: pouName,
                        ReturnType: returnType,
                        StCode: finalBody,
                        InputVars: inputVars.Count > 0 ? inputVars : null,
                        OutputVars: outputVars.Count > 0 ? outputVars : null,
                        InoutVars: inoutVars.Count > 0 ? inoutVars : null,
                        LocalVars: mergedTemps.Count > 0 ? mergedTemps : null,
                        Comment: docComment));
                }

                i = endIdx + 1;
                if (i < tokens.Count && tokens[i].Text == ";") i++;
                continue;
            }

            if (kw == "VAR_GLOBAL")
            {
                int secIdx = i + 1;
                bool isConst = false;
                bool isRetain = false;
                while (secIdx < tokens.Count && tokens[secIdx].IsWord && VarQualifierKeywords.Contains(tokens[secIdx].Text))
                {
                    var q = tokens[secIdx].Text.ToUpperInvariant();
                    if (q == "CONSTANT") isConst = true;
                    else if (q is "RETAIN" or "PERSISTENT") isRetain = true;
                    secIdx++;
                }

                int endVarIdx = FindKeyword(tokens, secIdx, "END_VAR");
                if (endVarIdx < 0)
                    throw new FormatException($"[{sourceLabel}] VAR_GLOBAL 缺少 END_VAR");

                if (options.IncludeGlobalVars)
                {
                    int declStartPos = secIdx < endVarIdx ? tokens[secIdx].Start : tokens[endVarIdx].Start;
                    globals.AddRange(ParseVarDeclarations(source, declStartPos, tokens[endVarIdx].Start, isConst, isRetain));
                }
                else
                {
                    warnings.Add($"[{sourceLabel}] 按两层分离规范跳过顶层 VAR_GLOBAL（如需写入 XML 请显式传 includeGlobalVars=true）。");
                }

                i = endVarIdx + 1;
                continue;
            }

            i++;
        }
    }

    private static void ParseTypeBlock(
        string source,
        List<CodeToken> tokens,
        int startIdx,
        int endIdx,
        string? outerLeadingCommentRaw,
        List<IecStructDef> structs,
        List<string> warnings)
    {
        int cur = startIdx;
        bool isFirstInTypeBlock = true;

        while (cur < endIdx)
        {
            if (!tokens[cur].IsWord)
            {
                cur++;
                continue;
            }

            var typeName = tokens[cur].Text;
            int prevEnd = cur > startIdx ? tokens[cur - 1].End : (startIdx > 0 ? tokens[startIdx - 1].End : 0);
            var localLeadingRaw = ExtractLeadingCommentRaw(source, prevEnd, tokens[cur].Start);

            string? comment = SummarizeHeaderComment(localLeadingRaw);
            if (string.IsNullOrWhiteSpace(comment) && isFirstInTypeBlock)
            {
                comment = SummarizeHeaderComment(outerLeadingCommentRaw);
            }
            isFirstInTypeBlock = false;

            if (cur + 2 < endIdx && tokens[cur + 1].Text == ":" &&
                tokens[cur + 2].Text.Equals("STRUCT", StringComparison.OrdinalIgnoreCase))
            {
                int structEndIdx = FindKeyword(tokens, cur + 3, "END_STRUCT", endIdx);
                if (structEndIdx < 0)
                    throw new FormatException($"结构体 {typeName} 缺少 END_STRUCT");

                int bodyStart = tokens[cur + 2].End;
                int bodyEnd = tokens[structEndIdx].Start;
                var members = ParseVarDeclarations(source, bodyStart, bodyEnd, isConst: false, isRetain: false);

                structs.Add(new IecStructDef(
                    Name: typeName,
                    Members: members,
                    Comment: comment));

                cur = structEndIdx + 1;
                if (cur < endIdx && tokens[cur].Text == ";") cur++;
                continue;
            }

            // 暂跳过非 STRUCT 类型定义（如枚举/别名），推进到下一个分号
            warnings.Add($"TYPE {typeName} 非 STRUCT 定义，当前解析器已跳过。");
            while (cur < endIdx && tokens[cur].Text != ";") cur++;
            if (cur < endIdx && tokens[cur].Text == ";") cur++;
        }
    }

    /// <summary>
    /// 解析变量声明块（STRUCT 成员或 VAR_* 内部声明），支持多变量同行、数组类型、初始值、行尾注释与紧邻上行注释。
    /// </summary>
    private static List<IecVarDef> ParseVarDeclarations(
        string source,
        int startPos,
        int endPos,
        bool isConst,
        bool isRetain)
    {
        var result = new List<IecVarDef>();
        if (endPos <= startPos) return result;

        int pos = startPos;
        int stmtStart = startPos;

        while (pos < endPos)
        {
            // 扫描到语句分号（自动跳过注释与字符串字面量）
            int semiPos = FindNextStatementSemicolon(source, pos, endPos);
            if (semiPos < 0) break;

            var stmtSegment = source[stmtStart..semiPos];

            // 提取同一行分号后的尾注（最常见风格：bFlag : BOOL; (* 注释 *) 或 // 注释）
            var (trailingComment, nextLineStart) = ReadSameLineCommentAfter(source, semiPos + 1, endPos);

            // 若同行无尾注，尝试从语句前导注释提取（跳过分隔线）
            string? comment = trailingComment;
            if (string.IsNullOrWhiteSpace(comment))
            {
                var leadRaw = ExtractLeadingCommentRaw(stmtSegment, 0, FindFirstCodeOffset(stmtSegment));
                var leadClean = CleanSingleComment(leadRaw);
                if (!string.IsNullOrWhiteSpace(leadClean) && !SeparatorLineRegex().IsMatch(leadClean))
                {
                    comment = leadClean;
                }
            }

            var codeOnly = StripCommentsPreserveStrings(stmtSegment).Trim();
            if (!string.IsNullOrWhiteSpace(codeOnly))
            {
                // 按顶层冒号拆分：左侧为变量名列表（可能含 AT %...），右侧为 类型 [:= 初值]
                int colonIdx = FindTopLevelChar(codeOnly, ':', excludeAssign: true);
                if (colonIdx > 0)
                {
                    var leftRaw = codeOnly[..colonIdx].Trim();
                    var rightRaw = codeOnly[(colonIdx + 1)..].Trim();

                    string? assignedDevice = null;
                    var atIdx = Regex.Match(leftRaw, @"\bAT\b", RegexOptions.IgnoreCase);
                    if (atIdx.Success)
                    {
                        assignedDevice = leftRaw[(atIdx.Index + atIdx.Length)..].Trim();
                        leftRaw = leftRaw[..atIdx.Index].Trim();
                    }

                    string dataType;
                    string? initialValue = null;
                    int assignIdx = FindTopLevelAssign(rightRaw);
                    if (assignIdx >= 0)
                    {
                        dataType = NormalizeTypeText(rightRaw[..assignIdx]);
                        initialValue = rightRaw[(assignIdx + 2)..].Trim();
                    }
                    else
                    {
                        dataType = NormalizeTypeText(rightRaw);
                    }

                    var varNames = leftRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    foreach (var vName in varNames)
                    {
                        if (string.IsNullOrWhiteSpace(vName)) continue;
                        result.Add(new IecVarDef(
                            Name: vName,
                            DataType: dataType,
                            InitialValue: initialValue,
                            Comment: string.IsNullOrWhiteSpace(comment) ? null : comment,
                            Retain: isRetain,
                            Constant: isConst,
                            AssignedDevice: assignedDevice));
                    }
                }
            }

            pos = nextLineStart;
            stmtStart = nextLineStart;
        }

        return result;
    }

    private static string BuildBodyWithOptionalHeader(string rawBody, string? leadingHeaderRaw, bool embedHeaderComment)
    {
        var body = (rawBody ?? string.Empty).Trim('\r', '\n');
        if (!embedHeaderComment || string.IsNullOrWhiteSpace(leadingHeaderRaw))
            return body;

        var trimmedHeader = leadingHeaderRaw.Trim();
        // 仅当头部注释是多行说明块（如标准头部注释框），且正文开头未重复包含时前置拼入
        if (!trimmedHeader.Contains('\n'))
            return body;

        var firstHeaderLine = trimmedHeader.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l) && !SeparatorLineRegex().IsMatch(l.Trim('*', '(', ')', ' ', '/')))?.Trim();
        if (!string.IsNullOrWhiteSpace(firstHeaderLine) && body.Contains(firstHeaderLine, StringComparison.Ordinal))
            return body;

        return string.IsNullOrWhiteSpace(body)
            ? trimmedHeader
            : trimmedHeader + "\n\n" + body;
    }

    /// <summary>
    /// 从大块头部注释或单行分隔注释中提炼简洁的工程树 Documentation 摘要。
    /// </summary>
    private static string? SummarizeHeaderComment(string? rawComment)
    {
        if (string.IsNullOrWhiteSpace(rawComment)) return null;

        var cleaned = CleanSingleComment(rawComment);
        if (string.IsNullOrWhiteSpace(cleaned)) return null;

        var lines = cleaned.Split('\n')
            .Select(l => l.Trim().TrimStart('*').Trim())
            .Where(l => !string.IsNullOrWhiteSpace(l) && !SeparatorLineRegex().IsMatch(l))
            .ToList();

        if (lines.Count == 0) return null;

        // 优先匹配标准头部里的“功能块名称 : ...” / “程序名称 : ...”
        foreach (var line in lines)
        {
            var m = HeaderTitleLineRegex().Match(line);
            if (m.Success)
            {
                var summary = m.Groups[1].Value.Trim();
                if (!string.IsNullOrWhiteSpace(summary))
                    return TruncateSingleLine(summary, 200);
            }
        }

        // 否则取首行有效说明（去掉左右装饰线，如 "---------- 1. 整线状态结构体 ----------"）
        var first = lines[0].Trim('-', '=', '*', ' ', '#');
        return string.IsNullOrWhiteSpace(first) ? null : TruncateSingleLine(first, 200);
    }

    private static string TruncateSingleLine(string text, int maxLen)
    {
        var single = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= maxLen ? single : single[..maxLen];
    }

    /// <summary>
    /// 提取位于 [searchFrom, targetPos) 之间、紧邻目标声明前方的注释原文（跳过空白，但若隔着其他代码则不跨过）。
    /// </summary>
    private static string? ExtractLeadingCommentRaw(string source, int searchFrom, int targetPos)
    {
        if (targetPos <= searchFrom || searchFrom < 0) return null;
        var slice = source[searchFrom..targetPos];
        int end = slice.Length;

        // 从后往前跳过纯空白
        while (end > 0 && char.IsWhiteSpace(slice[end - 1])) end--;
        if (end <= 0) return null;

        // 情况 1：紧邻前方是 (* ... *) 块注释
        if (end >= 2 && slice[end - 2] == '*' && slice[end - 1] == ')')
        {
            int depth = 1;
            int idx = end - 3;
            while (idx >= 1)
            {
                if (slice[idx - 1] == '*' && slice[idx] == ')')
                {
                    depth++;
                    idx -= 2;
                }
                else if (slice[idx - 1] == '(' && slice[idx] == '*')
                {
                    depth--;
                    if (depth == 0)
                    {
                        return slice[(idx - 1)..end];
                    }
                    idx -= 2;
                }
                else
                {
                    idx--;
                }
            }
            return null;
        }

        // 情况 2：紧邻前方是一行或多行 // 注释
        var lineEnd = end;
        var collected = new List<string>();
        while (lineEnd > 0)
        {
            int lineStart = slice.LastIndexOf('\n', lineEnd - 1) + 1;
            var lineText = slice[lineStart..lineEnd].Trim();
            if (lineText.StartsWith("//", StringComparison.Ordinal))
            {
                collected.Add(lineText);
                lineEnd = lineStart > 0 ? lineStart - 1 : 0;
                while (lineEnd > 0 && slice[lineEnd - 1] == '\r') lineEnd--;
            }
            else
            {
                break;
            }
        }

        if (collected.Count > 0)
        {
            collected.Reverse();
            return string.Join("\n", collected);
        }

        return null;
    }

    private static (string? Comment, int NextPos) ReadSameLineCommentAfter(string source, int pos, int limit)
    {
        int i = pos;
        while (i < limit && (source[i] == ' ' || source[i] == '\t')) i++;

        if (i >= limit || source[i] == '\n')
            return (null, i < limit && source[i] == '\n' ? i + 1 : i);

        // (* ... *)
        if (i + 1 < limit && source[i] == '(' && source[i + 1] == '*')
        {
            int start = i;
            int depth = 1;
            i += 2;
            while (i + 1 < limit && depth > 0)
            {
                if (source[i] == '(' && source[i + 1] == '*') { depth++; i += 2; }
                else if (source[i] == '*' && source[i + 1] == ')') { depth--; i += 2; }
                else i++;
            }
            var raw = source[start..Math.Min(i, limit)];
            while (i < limit && (source[i] == ' ' || source[i] == '\t')) i++;
            if (i < limit && source[i] == '\n') i++;
            return (CleanSingleComment(raw), i);
        }

        // // ...
        if (i + 1 < limit && source[i] == '/' && source[i + 1] == '/')
        {
            int nl = source.IndexOf('\n', i, limit - i);
            int commentEnd = nl >= 0 ? nl : limit;
            var raw = source[i..commentEnd];
            return (CleanSingleComment(raw), nl >= 0 ? nl + 1 : limit);
        }

        return (null, pos);
    }

    private static string? CleanSingleComment(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.StartsWith("(*", StringComparison.Ordinal) && s.EndsWith("*)", StringComparison.Ordinal) && s.Length >= 4)
        {
            s = s[2..^2].Trim();
        }
        else if (s.StartsWith("//", StringComparison.Ordinal))
        {
            var lines = s.Split('\n').Select(l =>
            {
                var t = l.Trim();
                return t.StartsWith("//", StringComparison.Ordinal) ? t[2..].Trim() : t;
            });
            s = string.Join("\n", lines).Trim();
        }
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static int FindFirstCodeOffset(string segment)
    {
        int i = 0;
        int len = segment.Length;
        while (i < len)
        {
            if (char.IsWhiteSpace(segment[i])) { i++; continue; }
            if (i + 1 < len && segment[i] == '(' && segment[i + 1] == '*')
            {
                int depth = 1;
                i += 2;
                while (i + 1 < len && depth > 0)
                {
                    if (segment[i] == '(' && segment[i + 1] == '*') { depth++; i += 2; }
                    else if (segment[i] == '*' && segment[i + 1] == ')') { depth--; i += 2; }
                    else i++;
                }
                continue;
            }
            if (i + 1 < len && segment[i] == '/' && segment[i + 1] == '/')
            {
                while (i < len && segment[i] != '\n') i++;
                continue;
            }
            return i;
        }
        return len;
    }

    private static string StripCommentsPreserveStrings(string text)
    {
        var sb = new StringBuilder(text.Length);
        int i = 0;
        int len = text.Length;
        while (i < len)
        {
            if (text[i] == '\'' || text[i] == '"')
            {
                char quote = text[i];
                sb.Append(quote);
                i++;
                while (i < len)
                {
                    if (text[i] == '$' && i + 1 < len)
                    {
                        sb.Append(text[i]);
                        sb.Append(text[i + 1]);
                        i += 2;
                        continue;
                    }
                    sb.Append(text[i]);
                    if (text[i] == quote) { i++; break; }
                    i++;
                }
                continue;
            }
            if (i + 1 < len && text[i] == '(' && text[i + 1] == '*')
            {
                int depth = 1;
                i += 2;
                while (i + 1 < len && depth > 0)
                {
                    if (text[i] == '(' && text[i + 1] == '*') { depth++; i += 2; }
                    else if (text[i] == '*' && text[i + 1] == ')') { depth--; i += 2; }
                    else i++;
                }
                sb.Append(' ');
                continue;
            }
            if (i + 1 < len && text[i] == '/' && text[i + 1] == '/')
            {
                while (i < len && text[i] != '\n') i++;
                sb.Append(' ');
                continue;
            }
            sb.Append(text[i]);
            i++;
        }
        return sb.ToString();
    }

    private static int FindNextStatementSemicolon(string source, int start, int limit)
    {
        int i = start;
        int parenDepth = 0;
        int bracketDepth = 0;
        while (i < limit)
        {
            char c = source[i];
            if (c == '\'' || c == '"')
            {
                i = SkipString(source, i, limit);
                continue;
            }
            if (c == '(' && i + 1 < limit && source[i + 1] == '*')
            {
                i = SkipBlockComment(source, i, limit);
                continue;
            }
            if (c == '/' && i + 1 < limit && source[i + 1] == '/')
            {
                while (i < limit && source[i] != '\n') i++;
                continue;
            }
            if (c == '(') parenDepth++;
            else if (c == ')' && parenDepth > 0) parenDepth--;
            else if (c == '[') bracketDepth++;
            else if (c == ']' && bracketDepth > 0) bracketDepth--;
            else if (c == ';' && parenDepth == 0 && bracketDepth == 0)
                return i;

            i++;
        }
        return -1;
    }

    private static int FindTopLevelChar(string s, char target, bool excludeAssign)
    {
        int paren = 0, bracket = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\'' || c == '"') { i = SkipString(s, i, s.Length) - 1; continue; }
            if (c == '(') paren++;
            else if (c == ')' && paren > 0) paren--;
            else if (c == '[') bracket++;
            else if (c == ']' && bracket > 0) bracket--;
            else if (c == target && paren == 0 && bracket == 0)
            {
                if (excludeAssign && target == ':' && i + 1 < s.Length && s[i + 1] == '=')
                {
                    i++;
                    continue;
                }
                return i;
            }
        }
        return -1;
    }

    private static int FindTopLevelAssign(string s)
    {
        int paren = 0, bracket = 0;
        for (int i = 0; i < s.Length - 1; i++)
        {
            char c = s[i];
            if (c == '\'' || c == '"') { i = SkipString(s, i, s.Length) - 1; continue; }
            if (c == '(') paren++;
            else if (c == ')' && paren > 0) paren--;
            else if (c == '[') bracket++;
            else if (c == ']' && bracket > 0) bracket--;
            else if (c == ':' && s[i + 1] == '=' && paren == 0 && bracket == 0)
                return i;
        }
        return -1;
    }

    private static string NormalizeTypeText(string raw)
    {
        return Regex.Replace(raw.Trim(), @"\s+", " ");
    }

    private static List<CodeToken> TokenizeCode(string source)
    {
        var tokens = new List<CodeToken>(1024);
        int i = 0;
        int len = source.Length;

        while (i < len)
        {
            char c = source[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }

            // 块注释 (* ... *)
            if (c == '(' && i + 1 < len && source[i + 1] == '*')
            {
                i = SkipBlockComment(source, i, len);
                continue;
            }

            // 行注释 // ...
            if (c == '/' && i + 1 < len && source[i + 1] == '/')
            {
                while (i < len && source[i] != '\n') i++;
                continue;
            }

            // 字符串字面量
            if (c == '\'' || c == '"')
            {
                int start = i;
                i = SkipString(source, i, len);
                tokens.Add(new CodeToken(source[start..i], start, i, IsWord: false));
                continue;
            }

            // 标识符 / 关键字
            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                i++;
                while (i < len && (char.IsLetterOrDigit(source[i]) || source[i] == '_')) i++;
                tokens.Add(new CodeToken(source[start..i], start, i, IsWord: true));
                continue;
            }

            // 双字符运算符 := / => / ..
            if (i + 1 < len && ((c == ':' && source[i + 1] == '=') ||
                                (c == '=' && source[i + 1] == '>') ||
                                (c == '.' && source[i + 1] == '.')))
            {
                tokens.Add(new CodeToken(source[i..(i + 2)], i, i + 2, IsWord: false));
                i += 2;
                continue;
            }

            // 其余单字符符号
            tokens.Add(new CodeToken(source[i..(i + 1)], i, i + 1, IsWord: false));
            i++;
        }

        return tokens;
    }

    private static int FindKeyword(List<CodeToken> tokens, int startIndex, string keyword, int? limitExclusive = null)
    {
        int end = limitExclusive ?? tokens.Count;
        for (int i = startIndex; i < end; i++)
        {
            if (tokens[i].IsWord && tokens[i].Text.Equals(keyword, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private static int SkipBlockComment(string s, int start, int limit)
    {
        int i = start + 2;
        int depth = 1;
        while (i + 1 < limit && depth > 0)
        {
            if (s[i] == '(' && s[i + 1] == '*') { depth++; i += 2; }
            else if (s[i] == '*' && s[i + 1] == ')') { depth--; i += 2; }
            else i++;
        }
        return Math.Min(i, limit);
    }

    private static int SkipString(string s, int start, int limit)
    {
        char quote = s[start];
        int i = start + 1;
        while (i < limit)
        {
            if (s[i] == '$' && i + 1 < limit) { i += 2; continue; }
            if (s[i] == quote) return i + 1;
            i++;
        }
        return limit;
    }
}
