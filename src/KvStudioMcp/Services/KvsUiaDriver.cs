using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Forms;
using KvStudioMcp.Models;

namespace KvStudioMcp.Services;

public sealed class KvsUiaDriver
{
    private const int SW_RESTORE = 9;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_SETTEXT = 0x000C;
    private const uint BM_CLICK = 0x00F5;
    private const int IDOK = 1;
    private const int CMB_FILENAME_ID = 1148;
    private const uint GA_ROOT = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int GetDlgCtrlID(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, string lParam);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    private static readonly TreeWalker Walker = TreeWalker.ControlViewWalker;

    // UIA client calls run on MTA; only Clipboard calls use a short-lived STA thread.
    private static T RunOnMta<T>(Func<T> action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA)
            return action();

        T? result = default;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { result = action(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        thread.Join();

        if (error is not null) throw new InvalidOperationException(error.Message, error);
        return result!;
    }

    private static T RunClipboardOnSta<T>(Func<T> action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return action();

        T? result = default;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { result = action(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (error is not null) throw new InvalidOperationException(error.Message, error);
        return result!;
    }

    // Reliable TreeWalker helpers (avoids managed UIA v2 FindFirst/FindAll(Descendants) skipping WinForms dock containers)
    private static AutomationElement? WalkFindFirst(AutomationElement root, Func<AutomationElement, bool> predicate, int maxDepth = 16, int maxNodes = 4000)
    {
        int visited = 0;
        return WalkFindFirstCore(root, predicate, 0, maxDepth, ref visited, maxNodes);
    }

    private static AutomationElement? WalkFindFirstCore(AutomationElement elem, Func<AutomationElement, bool> predicate, int depth, int maxDepth, ref int visited, int maxNodes)
    {
        if (depth > maxDepth || visited >= maxNodes) return null;
        visited++;

        if (depth > 0 && Safe(() => predicate(elem)))
            return elem;

        if (depth == maxDepth) return null;

        var child = Safe(() => Walker.GetFirstChild(elem));
        while (child is not null && visited < maxNodes)
        {
            var found = WalkFindFirstCore(child, predicate, depth + 1, maxDepth, ref visited, maxNodes);
            if (found is not null) return found;
            child = Safe(() => Walker.GetNextSibling(child));
        }
        return null;
    }

    private static List<AutomationElement> WalkFindAll(AutomationElement root, Func<AutomationElement, bool> predicate, int maxDepth = 16, int maxNodes = 4000)
    {
        var results = new List<AutomationElement>();
        int visited = 0;
        WalkFindAllCore(root, predicate, 0, maxDepth, ref visited, maxNodes, results);
        return results;
    }

    private static void WalkFindAllCore(AutomationElement elem, Func<AutomationElement, bool> predicate, int depth, int maxDepth, ref int visited, int maxNodes, List<AutomationElement> results)
    {
        if (depth > maxDepth || visited >= maxNodes) return;
        visited++;

        if (depth > 0 && Safe(() => predicate(elem)))
            results.Add(elem);

        if (depth == maxDepth) return;

        var child = Safe(() => Walker.GetFirstChild(elem));
        while (child is not null && visited < maxNodes)
        {
            WalkFindAllCore(child, predicate, depth + 1, maxDepth, ref visited, maxNodes, results);
            child = Safe(() => Walker.GetNextSibling(child));
        }
    }

    private static List<AutomationElement> GetDirectChildren(AutomationElement parent)
    {
        var list = new List<AutomationElement>();
        var child = Safe(() => Walker.GetFirstChild(parent));
        int guard = 0;
        while (child is not null && guard++ < 500)
        {
            list.Add(child);
            child = Safe(() => Walker.GetNextSibling(child));
        }
        return list;
    }

    // Fast Win32 EnumWindows (0.1ms, never touches unrelated apps' UI threads or hangs!)
    private static List<(IntPtr Hwnd, string ClassName, string Title)> EnumTopWindows(Func<uint, string, string, bool> filter)
    {
        var list = new List<(IntPtr, string, string)>();
        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            GetWindowThreadProcessId(hWnd, out uint wPid);
            var cls = new System.Text.StringBuilder(128);
            var txt = new System.Text.StringBuilder(256);
            GetClassName(hWnd, cls, cls.Capacity);
            GetWindowText(hWnd, txt, txt.Capacity);
            var c = cls.ToString();
            var t = txt.ToString();
            if (filter(wPid, c, t))
                list.Add((hWnd, c, t));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    private static List<AutomationElement> GetDesktopWindowsForPid(int pid)
    {
        var list = new List<AutomationElement>();
        foreach (var (hwnd, _, _) in EnumTopWindows((wPid, _, _) => wPid == (uint)pid))
        {
            var el = Safe(() => AutomationElement.FromHandle(hwnd));
            if (el is not null) list.Add(el);
        }
        return list;
    }

    private static (Process Proc, AutomationElement MainWin) FindKvsMainWindow()
    {
        var procs = Process.GetProcessesByName("Kvs");
        if (procs.Length == 0)
            throw new InvalidOperationException("未找到正在运行的 KV STUDIO (Kvs.exe) 进程，请先打开 KV STUDIO Ver.12G。");

        foreach (var proc in procs)
        {
            // 过滤掉 #32770 模态提示框（其标题通常也是 "KV STUDIO"），优先匹配带工程名的主窗体 "KV STUDIO -"
            var matches = EnumTopWindows((wPid, cls, title) =>
                wPid == (uint)proc.Id &&
                cls != "#32770" &&
                title.Contains("KV STUDIO", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(w => w.Title.Contains("KV STUDIO -", StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var (hwnd, _, _) in matches)
            {
                if (IsIconic(hwnd))
                {
                    ShowWindow(hwnd, SW_RESTORE);
                    SetForegroundWindow(hwnd);
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 2500)
                    {
                        Thread.Sleep(200);
                        var restored = Safe(() => AutomationElement.FromHandle(hwnd));
                        if (restored is not null && Safe(() => Walker.GetFirstChild(restored)) is not null)
                            return (proc, restored);
                    }
                }
                var win = AutomationElement.FromHandle(hwnd);
                return (proc, win);
            }
        }

        throw new InvalidOperationException("检测到 Kvs.exe 进程，但未找到可见的 KV STUDIO 主窗口（请检查是否在当前交互桌面运行且权限一致）。");
    }

    private static void BringToForeground(AutomationElement win)
    {
        var hwnd = new IntPtr(win.Current.NativeWindowHandle);
        if (IsIconic(hwnd))
        {
            ShowWindow(hwnd, SW_RESTORE);
            Thread.Sleep(500);
        }
        SetForegroundWindow(hwnd);
        Thread.Sleep(200);
    }

    public object GetProjectInfo() => RunOnMta(() =>
    {
        var (proc, mainWin) = FindKvsMainWindow();
        var title = Safe(() => mainWin.Current.Name) ?? "";
        var rect = Safe(() => mainWin.Current.BoundingRectangle);

        var statusTexts = new List<string>();
        var statusBar = WalkFindFirst(mainWin, e => e.Current.ControlType == ControlType.StatusBar, maxDepth: 4);
        if (statusBar is not null)
        {
            foreach (var item in GetDirectChildren(statusBar))
            {
                var t = Safe(() => item.Current.Name);
                if (!string.IsNullOrWhiteSpace(t)) statusTexts.Add(t);
            }
        }

        var treeItems = new List<object>();
        var tree = WalkFindFirst(mainWin, e => e.Current.AutomationId == "ProjectTreeView", maxDepth: 12);
        if (tree is not null)
        {
            treeItems = ReadTreeNodes(tree, depth: 0, maxDepth: 4);
        }

        return new
        {
            success = true,
            pid = proc.Id,
            windowTitle = title,
            windowRect = rect.IsEmpty ? "empty" : $"{(int)rect.X},{(int)rect.Y},{(int)rect.Width}x{(int)rect.Height}",
            statusBar = statusTexts,
            projectTree = treeItems
        };
    });

    private static List<object> ReadTreeNodes(AutomationElement container, int depth, int maxDepth)
    {
        var result = new List<object>();
        if (depth > maxDepth) return result;

        foreach (var child in GetDirectChildren(container))
        {
            if (Safe(() => child.Current.ControlType) == ControlType.TreeItem)
            {
                var name = Safe(() => child.Current.Name) ?? "";
                var children = ReadTreeNodes(child, depth + 1, maxDepth);
                if (children.Count > 0)
                    result.Add(new { name, children });
                else
                    result.Add(name);
            }
        }
        return result;
    }

    private static void TraceLog(string msg)
    {
        Console.Error.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {msg}");
    }

    public object ImportIecXml(string xmlFilePath, bool overwriteExisting = true, bool validateXsd = true) => RunOnMta(() =>
    {
        var fullPath = Path.GetFullPath(xmlFilePath);
        if (!File.Exists(fullPath))
            return (object)new { success = false, error = $"XML 文件不存在: {fullPath}" };

        if (validateXsd)
        {
            var (isValid, xsdErrors) = IecXmlGenerator.ValidateXmlFile(fullPath);
            if (!isValid)
                return new { success = false, error = "本地 IEC 61131-10 XSD 校验未通过，已中止导入。", xsdErrors };
        }

        TraceLog("Finding KV STUDIO main window...");
        var (proc, mainWin) = FindKvsMainWindow();
        var mainHwnd = new IntPtr(mainWin.Current.NativeWindowHandle); // Capture BEFORE any modal dialog opens!
        TraceLog($"Found KVS PID={proc.Id}, HWND=0x{mainHwnd.ToInt64():X}");
        BringToForeground(mainWin);

        var logs = new List<string>();

        // 1. Trigger Menu: 文件(F) -> 导入 -> IEC 61131-10 XML 导入
        TraceLog("Opening menu: 文件 -> 导入 -> IEC 61131-10 XML 导入");
        if (!InvokeImportIecXmlMenu(proc.Id, mainWin, logs))
        {
            return new { success = false, error = "无法触发菜单「文件(F) -> 导入 -> IEC 61131-10 XML 导入」。", logs };
        }

        // 2. Wait for Open File Dialog (#32770) via instant Win32 EnumWindows (never touches disabled mainWin!)
        TraceLog("Waiting for #32770 Open File dialog...");
        IntPtr openDlgHwnd = IntPtr.Zero;
        string openDlgTitle = "";
        var waitOpenSw = Stopwatch.StartNew();
        while (waitOpenSw.ElapsedMilliseconds < 6000)
        {
            var found = EnumTopWindows((wPid, cls, title) =>
                wPid == (uint)proc.Id &&
                (cls == "#32770" || title.Contains("打开") || title.Contains("导入") || title.Contains("Open")));
            var match = found.FirstOrDefault(x => x.Hwnd != mainHwnd);
            if (match.Hwnd != IntPtr.Zero)
            {
                openDlgHwnd = match.Hwnd;
                openDlgTitle = match.Title;
                break;
            }
            Thread.Sleep(100);
        }

        if (openDlgHwnd == IntPtr.Zero)
        {
            return new { success = false, error = "点击导入菜单后未检测到文件选择对话框。", logs };
        }
        TraceLog($"Open dialog appeared: '{openDlgTitle}' (0x{openDlgHwnd.ToInt64():X})");
        logs.Add($"打开文件对话框已出现: '{openDlgTitle}' (0x{openDlgHwnd.ToInt64():X})");

        // 3. Fill file path and click Open using fast Win32 child controls
        if (!FillWin32OpenFileDialogAndConfirm(openDlgHwnd, fullPath, logs))
        {
            return new { success = false, error = "无法在文件选择框中填入路径或点击打开。", logs };
        }
        TraceLog("Filled path and clicked Open; waiting for import completion/confirmation dialogs...");

        // 4. Handle post-import confirmation / overwrite / completion dialogs via instant Win32
        var handledDialogs = new List<object>();
        bool importCompleted = false;
        bool importFailed = false;
        string? failureReason = null;

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 20000)
        {
            Thread.Sleep(120);
            var modal = FindTopModalHwnd(proc.Id, mainHwnd, ignoreHwnd: openDlgHwnd);
            if (modal.Hwnd == IntPtr.Zero)
            {
                if (importCompleted) break;
                continue;
            }

            var (dlgTexts, dlgButtons) = ReadWin32DialogInfo(modal.Hwnd);
            var combinedText = string.Join(" | ", dlgTexts);
            var buttonNames = dlgButtons.Select(b => b.Text).ToList();

            handledDialogs.Add(new { title = modal.Title, className = modal.ClassName, text = combinedText, buttons = buttonNames });
            TraceLog($"Dialog: '{modal.Title}' | '{combinedText}' | buttons=[{string.Join(", ", buttonNames)}]");
            logs.Add($"弹窗: '{modal.Title}' | '{combinedText}' | 按钮=[{string.Join(", ", buttonNames)}]");

            if (combinedText.Contains("导入已完成") || combinedText.Contains("导入完成"))
            {
                ClickWin32MatchingButton(dlgButtons, "确定", "OK");
                importCompleted = true;
                WaitWindowClosed(modal.Hwnd, timeoutMs: 1500);
                break;
            }

            if (combinedText.Contains("导入失败") || combinedText.Contains("导入已中断") ||
                combinedText.Contains("读取失败") || combinedText.Contains("错误的格式") ||
                combinedText.Contains("无法导入"))
            {
                ClickWin32MatchingButton(dlgButtons, "确定", "OK");
                importFailed = true;
                failureReason = combinedText;
                WaitWindowClosed(modal.Hwnd, timeoutMs: 1500);
                break;
            }

            if (modal.Title.Contains("解决重复") ||
                (combinedText.Contains("重复") && buttonNames.Any(b => b.Contains("延续"))))
            {
                if (!overwriteExisting)
                {
                    ClickWin32MatchingButton(dlgButtons, "中止", "取消", "否");
                    importFailed = true;
                    failureReason = $"存在重名冲突且 overwriteExisting=false: {combinedText}";
                    WaitWindowClosed(modal.Hwnd, timeoutMs: 1500);
                    break;
                }

                var resolved = HandleResolveDuplicateDialog(modal.Hwnd, dlgButtons, logs);
                if (!resolved)
                {
                    return new
                    {
                        success = false,
                        error = "自动处理「解决重复」弹窗失败，请查看 logs 中的控件树信息。",
                        handledDialogs,
                        logs
                    };
                }
                WaitWindowClosed(modal.Hwnd, timeoutMs: 1500);
                continue;
            }

            if (combinedText.Contains("重复") || combinedText.Contains("覆盖") ||
                combinedText.Contains("替换") || combinedText.Contains("导入方法") ||
                combinedText.Contains("已存在") || combinedText.Contains("可以吗"))
            {
                if (overwriteExisting)
                {
                    if (!ClickWin32MatchingButton(dlgButtons, "全部覆盖", "覆盖", "替换", "是", "确定", "OK"))
                    {
                        SetForegroundWindow(modal.Hwnd);
                        SendKeys.SendWait("{ENTER}");
                    }
                }
                else
                {
                    ClickWin32MatchingButton(dlgButtons, "取消", "否");
                    importFailed = true;
                    failureReason = $"存在重名冲突且 overwriteExisting=false: {combinedText}";
                    break;
                }
                Thread.Sleep(300);
                continue;
            }

            if (dlgButtons.Count == 1 && (dlgButtons[0].Text.Contains("确定") || dlgButtons[0].Text.Contains("OK")))
            {
                PostMessage(dlgButtons[0].Hwnd, BM_CLICK, IntPtr.Zero, IntPtr.Zero);
                Thread.Sleep(300);
            }
            else if (sw.ElapsedMilliseconds > 8000)
            {
                return new
                {
                    success = false,
                    error = "遇到未识别的弹窗，已停止自动操作以便人工确认。",
                    handledDialogs,
                    logs
                };
            }
        }

        return new
        {
            success = importCompleted && !importFailed,
            importCompleted,
            error = failureReason,
            xmlFilePath = fullPath,
            handledDialogs,
            logs
        };
    });

    public BuildResult BuildAndGetOutput(int timeoutSeconds = 30) => RunOnMta(() =>
    {
        TraceLog("Finding KV STUDIO main window for build...");
        var (proc, mainWin) = FindKvsMainWindow();
        var mainHwnd = new IntPtr(mainWin.Current.NativeWindowHandle); // Capture before build starts!
        BringToForeground(mainWin);

        // 1. Trigger Build: click ToolBar button "转换(Ctrl+F9)" via its UIA bounding rect (avoids COM modal lock)
        var buildBtn = WalkFindFirst(mainWin,
            e => e.Current.ControlType == ControlType.Button &&
                 (e.Current.Name ?? "").Contains("转换", StringComparison.OrdinalIgnoreCase),
            maxDepth: 6);
        if (buildBtn is not null)
        {
            TraceLog($"Clicking build button: '{Safe(() => buildBtn.Current.Name)}'");
            ClickElementCenter(buildBtn);
        }
        else
        {
            TraceLog("Build button not found, sending Ctrl+F9");
            SendKeys.SendWait("^{F9}");
        }

        // 2. Wait for build to complete & handle "转换结果" modal dialog (has 2 buttons: "详细(D)..." + "OK")
        var sw = Stopwatch.StartNew();
        string? dialogSummary = null;
        bool sawConversionDialog = false;
        Thread.Sleep(200);

        while (sw.Elapsed.TotalSeconds < timeoutSeconds)
        {
            var modal = FindTopModalHwnd(proc.Id, mainHwnd, IntPtr.Zero);
            if (modal.Hwnd != IntPtr.Zero)
            {
                var (texts, btns) = ReadWin32DialogInfo(modal.Hwnd);
                var combined = string.Join(" | ", texts);
                TraceLog($"Build dialog: '{modal.Title}' | '{combined}' | buttons=[{string.Join(", ", btns.Select(b => b.Text))}]");

                if (modal.Title.Contains("转换结果") || combined.Contains("转换成功") || combined.Contains("转换失败") || combined.Contains("转换错误"))
                {
                    dialogSummary = combined;
                    sawConversionDialog = true;
                    ClickWin32MatchingButton(btns, "OK", "确定");
                    WaitWindowClosed(modal.Hwnd, timeoutMs: 1500);
                    Thread.Sleep(150);
                    break;
                }

                if (btns.Any(b => b.Text == "OK" || b.Text == "确定"))
                {
                    ClickWin32MatchingButton(btns, "OK", "确定");
                    WaitWindowClosed(modal.Hwnd, timeoutMs: 1500);
                    continue;
                }

                // Progress dialog without OK button — keep waiting
                Thread.Sleep(150);
                continue;
            }

            if (sawConversionDialog)
            {
                Thread.Sleep(150);
                break;
            }

            var status = ReadPrimaryStatusText(mainWin);
            // Ver.13 首次冷编译可能耗时 2~4 秒才弹出「转换结果」，因此未见过弹窗前至少等待 4000ms 再按状态栏退出
            if (sw.ElapsedMilliseconds > 4000 && (status.Contains("就绪") || status.Contains("完成") || status.Contains("Ready")))
            {
                Thread.Sleep(250);
                var lateModal = FindTopModalHwnd(proc.Id, mainHwnd, IntPtr.Zero);
                if (lateModal.Hwnd != IntPtr.Zero) continue;
                break;
            }
            Thread.Sleep(120);
        }

        // 右键输出树之前，兜底清理一次可能延迟弹出的「转换结果」模态框，防右键菜单被挡住
        for (int i = 0; i < 3; i++)
        {
            var stray = FindTopModalHwnd(proc.Id, mainHwnd, IntPtr.Zero);
            if (stray.Hwnd == IntPtr.Zero) break;
            var (sTexts, sBtns) = ReadWin32DialogInfo(stray.Hwnd);
            var sJoin = string.Join(" | ", sTexts);
            if (stray.Title.Contains("转换结果") || sJoin.Contains("转换成功") || sJoin.Contains("转换失败"))
            {
                dialogSummary ??= sJoin;
                ClickWin32MatchingButton(sBtns, "OK", "确定");
                WaitWindowClosed(stray.Hwnd, timeoutMs: 2000);
                Thread.Sleep(250);
            }
            else break;
        }

        // Ensure main window is foreground before right-clicking outputTreeControl1
        BringToForeground(mainWin);

        // 3. Copy text from outputTreeControl1 via right-click -> "复制"
        var (rawOutput, debugNote) = CopyOutputTreeText(proc.Id, mainWin);
        if (string.IsNullOrWhiteSpace(rawOutput))
        {
            // Fallback: if conversion dialog explicitly said "转换成功", report passed with dialog summary
            if (!string.IsNullOrWhiteSpace(dialogSummary) && dialogSummary.Contains("转换成功"))
            {
                return new BuildResult(
                    Success: true,
                    Passed: true,
                    ErrorCount: 0,
                    WarningCount: 0,
                    Diagnostics: new List<BuildDiagnostic>(),
                    RawOutput: dialogSummary,
                    Note: $"已从转换结果弹窗确认转换成功（输出树复制调试: {debugNote}）"
                );
            }

            return new BuildResult(
                Success: false,
                Passed: false,
                ErrorCount: 0,
                WarningCount: 0,
                Diagnostics: new List<BuildDiagnostic>(),
                RawOutput: dialogSummary ?? "",
                Note: $"未能从输出窗口 (outputTreeControl1) 复制到文本。调试信息: {debugNote}"
            );
        }

        var parsed = OutputParser.Parse(rawOutput);
        if (!string.IsNullOrWhiteSpace(dialogSummary))
        {
            return parsed with { Note = dialogSummary };
        }
        return parsed;
    });

    public object SaveProject() => RunOnMta(() =>
    {
        var (_, mainWin) = FindKvsMainWindow();
        BringToForeground(mainWin);
        SendKeys.SendWait("^s");
        Thread.Sleep(400);
        return new
        {
            success = true,
            windowTitle = Safe(() => mainWin.Current.Name) ?? ""
        };
    });

    public object ToggleSimulator(bool start) => RunOnMta(() =>
    {
        var (_, mainWin) = FindKvsMainWindow();
        BringToForeground(mainWin);
        var btnName = start ? "模拟器(Ctrl+F2)" : "返回编辑器(Ctrl+F1)";
        var btn = WalkFindFirst(mainWin,
            e => e.Current.ControlType == ControlType.Button &&
                 (e.Current.Name ?? "").Contains(btnName, StringComparison.OrdinalIgnoreCase),
            maxDepth: 6);
        if (btn is null)
            return (object)new { success = false, error = $"未找到工具栏按钮: {btnName}" };

        InvokeButton(btn);
        Thread.Sleep(500);
        return new { success = true, invoked = Safe(() => btn.Current.Name) };
    });

    public object SetClipboardText(string text) => RunClipboardOnSta(() =>
    {
        Clipboard.SetText(text, TextDataFormat.UnicodeText);
        return (object)new { success = true, length = text.Length };
    });

    /// <summary>
    /// 截取 KV STUDIO 主窗口或当前模态弹窗画面，返回 PNG 路径及精确屏幕坐标矩形。
    /// </summary>
    public object CaptureScreenshot(string? outputPath = null, string target = "main", bool bringToFront = true) => RunOnMta(() =>
    {
        var (proc, mainWin) = FindKvsMainWindow();
        var mainHwnd = new IntPtr(mainWin.Current.NativeWindowHandle);
        var modal = FindTopModalHwnd(proc.Id, mainHwnd, IntPtr.Zero);

        IntPtr captureHwnd = mainHwnd;
        string captureTitle = Safe(() => mainWin.Current.Name) ?? "";

        if (target.Equals("modal", StringComparison.OrdinalIgnoreCase) && modal.Hwnd != IntPtr.Zero)
        {
            captureHwnd = modal.Hwnd;
            captureTitle = modal.Title;
        }

        if (bringToFront)
        {
            if (IsIconic(mainHwnd)) ShowWindow(mainHwnd, SW_RESTORE);
            SetForegroundWindow(modal.Hwnd != IntPtr.Zero ? modal.Hwnd : mainHwnd);
            Thread.Sleep(250);
        }

        if (!GetWindowRect(captureHwnd, out var rect))
            return (object)new { success = false, error = "GetWindowRect 失败，无法获取 KV STUDIO 窗口矩形。" };

        int x = rect.Left;
        int y = rect.Top;
        int w = Math.Max(1, rect.Right - rect.Left);
        int h = Math.Max(1, rect.Bottom - rect.Top);

        if (string.IsNullOrWhiteSpace(outputPath))
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "kvstudio-mcp",
                "screenshots");
            Directory.CreateDirectory(dir);
            outputPath = Path.Combine(dir, $"kvs_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");
        }
        else
        {
            outputPath = Path.GetFullPath(outputPath);
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        }

        using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(x, y, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
            bmp.Save(outputPath, ImageFormat.Png);
        }

        return new
        {
            success = true,
            imagePath = outputPath,
            target = captureHwnd == modal.Hwnd ? "modal" : "main",
            windowTitle = captureTitle,
            hwnd = $"0x{captureHwnd.ToInt64():X}",
            hasModal = modal.Hwnd != IntPtr.Zero,
            modalTitle = modal.Hwnd != IntPtr.Zero ? modal.Title : null,
            rect = new { x, y, width = w, height = h }
        };
    });

    /// <summary>
    /// 读取 KV STUDIO 主窗口或模态弹窗（可按 AutomationId/Name 筛选子树）的 UIA 控件树与屏幕坐标。
    /// </summary>
    public object DumpUiTree(
        string target = "auto",
        string? automationId = null,
        string? nameContains = null,
        int maxDepth = 6,
        int maxNodes = 200) => RunOnMta(() =>
    {
        var (proc, mainWin) = FindKvsMainWindow();
        var mainHwnd = new IntPtr(mainWin.Current.NativeWindowHandle);
        var modal = FindTopModalHwnd(proc.Id, mainHwnd, IntPtr.Zero);

        AutomationElement root = mainWin;
        string targetKind = "main";
        if ((target.Equals("modal", StringComparison.OrdinalIgnoreCase) || target.Equals("auto", StringComparison.OrdinalIgnoreCase))
            && modal.Hwnd != IntPtr.Zero)
        {
            var modalEl = Safe(() => AutomationElement.FromHandle(modal.Hwnd));
            if (modalEl is not null)
            {
                root = modalEl;
                targetKind = "modal";
            }
        }

        if (!string.IsNullOrWhiteSpace(automationId))
        {
            var sub = WalkFindFirst(root, e => string.Equals(e.Current.AutomationId, automationId, StringComparison.OrdinalIgnoreCase), maxDepth: 12);
            if (sub is null)
                return (object)new { success = false, error = $"在 {targetKind} 窗口中未找到 AutomationId='{automationId}' 的控件" };
            root = sub;
        }
        else if (!string.IsNullOrWhiteSpace(nameContains))
        {
            var sub = WalkFindFirst(root, e => (e.Current.Name ?? "").Contains(nameContains, StringComparison.OrdinalIgnoreCase), maxDepth: 12);
            if (sub is null)
                return (object)new { success = false, error = $"在 {targetKind} 窗口中未找到名称包含 '{nameContains}' 的控件" };
            root = sub;
        }

        maxDepth = Math.Clamp(maxDepth, 1, 12);
        maxNodes = Math.Clamp(maxNodes, 10, 600);
        var lines = new List<string>();
        DumpUiaTreeLimited(root, 0, maxDepth, maxNodes, lines);

        var r = Safe(() => root.Current.BoundingRectangle);
        return new
        {
            success = true,
            target = targetKind,
            rootName = Safe(() => root.Current.Name) ?? "",
            rootAutoId = Safe(() => root.Current.AutomationId) ?? "",
            rect = r.IsEmpty ? null : new { x = (int)r.X, y = (int)r.Y, width = (int)r.Width, height = (int)r.Height },
            nodeCount = lines.Count,
            truncated = lines.Count >= maxNodes,
            lines
        };
    });

    private static void DumpUiaTreeLimited(AutomationElement el, int depth, int maxDepth, int maxNodes, List<string> lines)
    {
        if (depth > maxDepth || lines.Count >= maxNodes) return;
        var indent = new string(' ', depth * 2);
        var ct = Safe(() => el.Current.ControlType.ProgrammaticName.Replace("ControlType.", "")) ?? "?";
        var name = Safe(() => el.Current.Name) ?? "";
        var aid = Safe(() => el.Current.AutomationId) ?? "";
        var en = Safe(() => el.Current.IsEnabled);
        var r = Safe(() => el.Current.BoundingRectangle);
        var rectStr = r.IsEmpty ? "empty" : $"{(int)r.X},{(int)r.Y},{(int)r.Width}x{(int)r.Height}";
        lines.Add($"{indent}[{ct}] Name='{name}' AutoId='{aid}' En={en} Rect={rectStr}");
        foreach (var ch in GetDirectChildren(el))
        {
            if (lines.Count >= maxNodes) break;
            DumpUiaTreeLimited(ch, depth + 1, maxDepth, maxNodes, lines);
        }
    }

    /// <summary>
    /// 仅限 KV STUDIO 进程窗口内的受控 GUI 动作（安全围栏：禁止操作非 Kvs.exe 窗口）。
    /// 支持 action: click | double_click | right_click | send_keys | paste_text | scroll
    /// </summary>
    public object PerformUiAction(
        string action,
        int? x = null,
        int? y = null,
        bool relativeToWindow = false,
        string? keys = null,
        string? text = null,
        int scrollDelta = -360,
        int delayMs = 250) => RunOnMta(() =>
    {
        var (proc, mainWin) = FindKvsMainWindow();
        var mainHwnd = new IntPtr(mainWin.Current.NativeWindowHandle);
        var modal = FindTopModalHwnd(proc.Id, mainHwnd, IntPtr.Zero);
        var activeHwnd = modal.Hwnd != IntPtr.Zero ? modal.Hwnd : mainHwnd;

        if (IsIconic(mainHwnd)) ShowWindow(mainHwnd, SW_RESTORE);

        // 智能焦点保护：点击弹出菜单(#32768/ToolStripDropDown)或已在前台的 Kvs.exe 浮窗(如「变量编辑」)时，
        // 绝不强行 SetForegroundWindow(mainHwnd)，防止顶掉右键菜单或夺走浮窗键盘焦点。
        bool skipForceMainFocus = false;
        IntPtr targetFocusHwnd = activeHwnd;

        if (!relativeToWindow && x.HasValue && y.HasValue)
        {
            var hitHwnd = WindowFromPoint(new POINT { X = x.Value, Y = y.Value });
            if (hitHwnd != IntPtr.Zero)
            {
                GetWindowThreadProcessId(hitHwnd, out var hitPid);
                var hitClsSb = new System.Text.StringBuilder(128);
                GetClassName(hitHwnd, hitClsSb, hitClsSb.Capacity);
                var hitCls = hitClsSb.ToString();

                var rootHwnd = GetAncestor(hitHwnd, GA_ROOT);
                var rootClsSb = new System.Text.StringBuilder(128);
                var rootTitleSb = new System.Text.StringBuilder(256);
                if (rootHwnd != IntPtr.Zero)
                {
                    GetClassName(rootHwnd, rootClsSb, rootClsSb.Capacity);
                    GetWindowText(rootHwnd, rootTitleSb, rootTitleSb.Capacity);
                }
                var rootCls = rootClsSb.ToString();
                var rootTitle = rootTitleSb.ToString();

                bool isPopupMenu = hitCls == "#32768" || rootCls == "#32768"
                    || (hitPid == (uint)proc.Id && string.IsNullOrEmpty(rootTitle) && rootHwnd != mainHwnd && rootCls.Contains("WindowsForms10.Window"));

                if (isPopupMenu)
                {
                    skipForceMainFocus = true;
                }
                else if (hitPid == (uint)proc.Id && rootHwnd != IntPtr.Zero)
                {
                    targetFocusHwnd = rootHwnd;
                }
            }
        }
        else if (!x.HasValue || !y.HasValue)
        {
            var fgHwnd = GetForegroundWindow();
            if (fgHwnd != IntPtr.Zero)
            {
                GetWindowThreadProcessId(fgHwnd, out var fgPid);
                if (fgPid == (uint)proc.Id && modal.Hwnd == IntPtr.Zero)
                {
                    // 当前前台窗口已是 Kvs.exe 自己的浮窗(如 KvVariableForm)或主窗体，保持其焦点
                    skipForceMainFocus = true;
                }
            }
        }

        if (!skipForceMainFocus && targetFocusHwnd != IntPtr.Zero)
        {
            if (GetForegroundWindow() != targetFocusHwnd)
            {
                SetForegroundWindow(targetFocusHwnd);
                Thread.Sleep(150);
            }
        }

        int? absX = x;
        int? absY = y;
        if (relativeToWindow && x.HasValue && y.HasValue)
        {
            if (GetWindowRect(activeHwnd, out var wRect))
            {
                absX = wRect.Left + x.Value;
                absY = wRect.Top + y.Value;
            }
        }

        // 安全围栏校验：若动作含坐标点击/滚动，先检查目标点下方的窗口必须属于 Kvs.exe 或其弹出菜单 (#32768)
        bool ValidatePointInKvs(int px, int py, out string err)
        {
            var hitHwnd = WindowFromPoint(new POINT { X = px, Y = py });
            if (hitHwnd == IntPtr.Zero)
            {
                err = $"安全围栏拦截：坐标 ({px},{py}) 未命中任何窗口。";
                return false;
            }
            GetWindowThreadProcessId(hitHwnd, out var hitPid);
            var cls = new System.Text.StringBuilder(128);
            GetClassName(hitHwnd, cls, cls.Capacity);
            var clsName = cls.ToString();

            if (hitPid == (uint)proc.Id || clsName == "#32768")
            {
                err = "";
                return true;
            }

            string hitProcName = Safe(() => Process.GetProcessById((int)hitPid).ProcessName) ?? $"PID={hitPid}";
            err = $"安全围栏拦截：坐标 ({px},{py}) 命中了非 KV STUDIO 进程窗口 ({hitProcName}, cls='{clsName}')，已拒绝操作。";
            return false;
        }

        var act = (action ?? "").Trim().ToLowerInvariant();
        delayMs = Math.Clamp(delayMs, 50, 5000);

        switch (act)
        {
            case "click":
            case "double_click":
            case "right_click":
            {
                if (!absX.HasValue || !absY.HasValue)
                    return (object)new { success = false, error = $"{act} 需要提供 x 和 y 坐标" };
                if (!ValidatePointInKvs(absX.Value, absY.Value, out var err))
                    return new { success = false, error = err };

                SetCursorPos(absX.Value, absY.Value);
                Thread.Sleep(60);
                if (act == "right_click")
                {
                    mouse_event(MOUSEEVENTF_RIGHTDOWN, 0, 0, 0, UIntPtr.Zero);
                    Thread.Sleep(40);
                    mouse_event(MOUSEEVENTF_RIGHTUP, 0, 0, 0, UIntPtr.Zero);
                }
                else
                {
                    mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                    Thread.Sleep(35);
                    mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                    if (act == "double_click")
                    {
                        Thread.Sleep(60);
                        mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                        Thread.Sleep(35);
                        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                    }
                }
                Thread.Sleep(delayMs);
                return new { success = true, action = act, x = absX.Value, y = absY.Value };
            }

            case "scroll":
            {
                if (!absX.HasValue || !absY.HasValue)
                    return new { success = false, error = "scroll 需要提供 x 和 y 坐标" };
                if (!ValidatePointInKvs(absX.Value, absY.Value, out var err))
                    return new { success = false, error = err };

                SetCursorPos(absX.Value, absY.Value);
                Thread.Sleep(60);
                mouse_event(MOUSEEVENTF_WHEEL, 0, 0, unchecked((uint)scrollDelta), UIntPtr.Zero);
                Thread.Sleep(delayMs);
                return new { success = true, action = act, x = absX.Value, y = absY.Value, scrollDelta };
            }

            case "send_keys":
            {
                if (string.IsNullOrEmpty(keys))
                    return new { success = false, error = "send_keys 需要提供 keys 参数" };
                if (absX.HasValue && absY.HasValue)
                {
                    if (!ValidatePointInKvs(absX.Value, absY.Value, out var err))
                        return new { success = false, error = err };
                    ClickPoint(absX.Value, absY.Value);
                    Thread.Sleep(100);
                }
                SendKeys.SendWait(keys);
                Thread.Sleep(delayMs);
                return new { success = true, action = act, keys };
            }

            case "paste_text":
            {
                if (text is null)
                    return new { success = false, error = "paste_text 需要提供 text 参数" };
                if (absX.HasValue && absY.HasValue)
                {
                    if (!ValidatePointInKvs(absX.Value, absY.Value, out var err))
                        return new { success = false, error = err };
                    ClickPoint(absX.Value, absY.Value);
                    Thread.Sleep(100);
                }
                RunClipboardOnSta(() => { Clipboard.SetText(text, TextDataFormat.UnicodeText); return true; });
                Thread.Sleep(60);
                SendKeys.SendWait("^v");
                Thread.Sleep(delayMs);
                return new { success = true, action = act, length = text.Length };
            }

            default:
                return new { success = false, error = $"不支持的 action: '{action}'（支持 click/double_click/right_click/send_keys/paste_text/scroll）" };
        }
    });

    // =========================================================================
    // 新增高频工程操作工具：
    //   1. DeleteProjectItems  (kvs_delete_items)
    //   2. ManageVarGroup      (kvs_manage_var_group)
    //   3. ExportMnemonic      (kvs_export_mnemonic)
    // =========================================================================

    private static readonly HashSet<string> ProtectedTreeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Main", "(Default)", "(Default) 用户全局", "(System)", "单元配置", "变量", "单元IO变量", "数据类型",
        "运转记录设定", "CPU 系统设定", "用户认证设定", "Universal Library",
        "程序", "每次扫描执行型模块", "初始化模块", "后备模块", "固定周期模块",
        "中断模块", "单元间同步模块", "功能块", "函数", "用户文档"
    };

    /// <summary>
    /// 按依赖反序（程序模块 -> 功能块/函数 -> 结构体 -> 变量组）一键安全删除工程树对象。
    /// 内置受保护系统节点白名单，并在点击确认前核对弹窗文本包含目标名称。
    /// </summary>
    public object DeleteProjectItems(
        List<string>? programs,
        List<string>? functionBlocks,
        List<string>? structs,
        List<string>? varGroups,
        bool buildAfterDelete = false) => RunOnMta(() =>
    {
        var (proc, mainWin) = FindKvsMainWindow();
        var mainHwnd = new IntPtr(mainWin.Current.NativeWindowHandle);
        BringToForeground(mainWin);

        var deleted = new List<object>();
        var notFound = new List<object>();
        var skipped = new List<object>();
        var failed = new List<object>();
        var logs = new List<string>();

        // 严格按依赖反序构建删除队列，避免被引用导致删除失败或残留编译错误
        var queue = new List<(string Kind, string Name)>();
        if (programs is not null) queue.AddRange(programs.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => ("program", s.Trim())));
        if (functionBlocks is not null) queue.AddRange(functionBlocks.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => ("functionBlock", s.Trim())));
        if (structs is not null) queue.AddRange(structs.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => ("struct", s.Trim())));
        if (varGroups is not null) queue.AddRange(varGroups.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => ("varGroup", s.Trim())));

        if (queue.Count == 0)
            return (object)new { success = false, error = "未提供任何待删除对象名称（programs / functionBlocks / structs / varGroups 均为空）" };

        foreach (var (kind, targetName) in queue)
        {
            if (ProtectedTreeNames.Contains(targetName))
            {
                skipped.Add(new { kind, name = targetName, reason = "受保护的系统/默认节点，已禁止删除" });
                logs.Add($"[跳过] 受保护节点: {kind}:{targetName}");
                continue;
            }

            var tree = WalkFindFirst(mainWin, e => e.Current.AutomationId == "ProjectTreeView", maxDepth: 12);
            if (tree is null)
            {
                failed.Add(new { kind, name = targetName, error = "未找到左侧 ProjectTreeView 工程树" });
                break;
            }

            var targetNode = FindProjectTreeItem(tree, kind, targetName);
            if (targetNode is null)
            {
                notFound.Add(new { kind, name = targetName });
                logs.Add($"[未找到] {kind}:{targetName}");
                continue;
            }

            string rawNodeName = Safe(() => targetNode.Current.Name) ?? targetName;
            logs.Add($"定位到 {kind} 节点: '{rawNodeName}'");

            BringToForeground(mainWin);
            if (!FocusAndSelectTreeItem(tree, targetNode))
            {
                failed.Add(new { kind, name = targetName, error = "无法选中工程树节点" });
                continue;
            }

            Thread.Sleep(150);
            SendKeys.SendWait("{DELETE}");

            // 等待删除确认弹窗出现（最多 3 秒）
            var dlg = WaitTopModalHwnd(proc.Id, mainHwnd, IntPtr.Zero, timeoutMs: 3000);
            if (dlg.Hwnd == IntPtr.Zero)
            {
                failed.Add(new { kind, name = targetName, error = "发送 Delete 后未出现删除确认弹窗（节点可能不可删除或被占用）" });
                logs.Add($"[失败] {kind}:{targetName} 未弹出确认框");
                continue;
            }

            var (texts, buttons) = ReadWin32DialogInfo(dlg.Hwnd);
            var joinedText = string.Join(" | ", texts);
            logs.Add($"确认弹窗: title='{dlg.Title}' text='{joinedText}'");

            // 二次安全核验：确认弹窗文本必须包含目标名称，防止坐标偏移误删其他对象
            if (!joinedText.Contains(targetName, StringComparison.OrdinalIgnoreCase))
            {
                ClickWin32MatchingButton(buttons, "取消", "Cancel", "否", "No");
                failed.Add(new { kind, name = targetName, error = $"弹窗文本未包含目标名 '{targetName}'，已安全取消！弹窗内容: {joinedText}" });
                logs.Add($"[安全取消] 弹窗内容不匹配 {targetName}");
                Thread.Sleep(250);
                continue;
            }

            bool clicked = ClickWin32MatchingButton(buttons, "确定", "是", "OK", "Yes");
            if (!clicked)
            {
                SendKeys.SendWait("{ENTER}");
            }

            // 等待弹窗关闭
            WaitWindowClosed(dlg.Hwnd, timeoutMs: 3000);
            Thread.Sleep(250);

            deleted.Add(new { kind, name = targetName, rawNodeName });
            logs.Add($"[已删除] {kind}:{targetName}");
        }

        BuildResult? buildRes = null;
        if (buildAfterDelete)
        {
            buildRes = BuildAndGetOutput();
        }

        return new
        {
            success = failed.Count == 0 && (buildRes is null || buildRes.Passed),
            deletedCount = deleted.Count,
            deleted,
            notFound,
            skipped,
            failed,
            buildResult = buildRes,
            logs
        };
    });

    /// <summary>
    /// 管理 KV STUDIO 全局自定义变量分组：
    ///   - create      : 在左侧「变量」节点下新建全局自定义分组（已存在则幂等返回）
    ///   - paste_tsv   : 打开目标分组的「变量编辑」浮窗，将 TSV（或由 variables 生成）粘贴到变量名列
    ///   - clear_group : 打开目标分组（含 (Default)）逐行 Shift+Del 清空全部变量行
    ///   - close_editor: 关闭当前打开的「变量编辑」浮窗
    /// </summary>
    public object ManageVarGroup(
        string action,
        string groupName,
        string? tsvText = null,
        List<IecVarDef>? variables = null,
        int startRowIndex = 0,
        bool closeAfter = true) => RunOnMta(() =>
    {
        var act = (action ?? "").Trim().ToLowerInvariant();
        var logs = new List<string>();
        var (proc, mainWin) = FindKvsMainWindow();
        var mainHwnd = new IntPtr(mainWin.Current.NativeWindowHandle);

        if (act == "close_editor")
        {
            bool closed = CloseVarEditorForm(proc.Id, logs);
            return (object)new { success = true, action = act, closed, logs };
        }

        if (string.IsNullOrWhiteSpace(groupName))
            return new { success = false, error = "groupName 不能为空" };

        groupName = groupName.Trim();

        if (act == "create")
        {
            if (groupName.Equals("(Default)", StringComparison.OrdinalIgnoreCase) ||
                groupName.Equals("(System)", StringComparison.OrdinalIgnoreCase))
                return new { success = false, error = $"'{groupName}' 为系统保留组名，不可新建" };

            BringToForeground(mainWin);
            var tree = WalkFindFirst(mainWin, e => e.Current.AutomationId == "ProjectTreeView", maxDepth: 12);
            if (tree is null)
                return new { success = false, error = "未找到 ProjectTreeView" };

            var existing = FindProjectTreeItem(tree, "varGroup", groupName);
            if (existing is not null)
            {
                logs.Add($"变量组 '{groupName}' 已存在，跳过新建");
                return new { success = true, action = act, groupName, alreadyExists = true, logs };
            }

            var varsRoot = GetDirectChildren(tree).FirstOrDefault(c =>
                Safe(() => c.Current.ControlType) == ControlType.TreeItem &&
                ExtractPureTreeItemName(Safe(() => c.Current.Name) ?? "") == "变量");
            if (varsRoot is null)
                return new { success = false, error = "未找到左侧工程树「变量」根节点" };

            FocusAndSelectTreeItem(tree, varsRoot);
            Thread.Sleep(150);
            SendKeys.SendWait("+{F10}");
            Thread.Sleep(350);

            var addItem = FindPopupMenuItem(proc.Id, mainWin, varsRoot, "新建变量组", exactPrefer: false)
                          ?? FindPopupMenuItem(proc.Id, mainWin, varsRoot, "新建群组", exactPrefer: false)
                          ?? FindPopupMenuItem(proc.Id, mainWin, varsRoot, "新建", exactPrefer: false);
            if (addItem is not null)
            {
                logs.Add($"点击右键菜单: '{Safe(() => addItem.Current.Name)}'");
                ClickElementCenter(addItem);
            }
            else
            {
                logs.Add("未通过 UIA 抓到「新建变量组/新建群组」菜单项，回退发送快捷键 'a'");
                SendKeys.SendWait("a");
            }

            var dlg = WaitTopModalHwnd(proc.Id, mainHwnd, IntPtr.Zero, timeoutMs: 3000);
            if (dlg.Hwnd == IntPtr.Zero)
                return new { success = false, error = "触发新建变量组后未检测到输入对话框", logs };

            logs.Add($"新建变量组弹窗出现: '{dlg.Title}' (0x{dlg.Hwnd.ToInt64():X})");
            var dlgEl = Safe(() => AutomationElement.FromHandle(dlg.Hwnd));
            bool wrote = false;
            AutomationElement? editEl = null;
            if (dlgEl is not null)
            {
                editEl = WalkFindFirst(dlgEl, e => e.Current.AutomationId == "_kvsTextBox", maxDepth: 6)
                         ?? WalkFindFirst(dlgEl, e => e.Current.ControlType == ControlType.Edit, maxDepth: 6);
                if (editEl is not null && editEl.TryGetCurrentPattern(ValuePattern.Pattern, out var vpObj) && vpObj is ValuePattern vp)
                {
                    if (Safe(() => { vp.SetValue(groupName); return true; }))
                    {
                        wrote = true;
                        logs.Add($"已通过 ValuePattern 填入变量组名: {groupName}");
                    }
                }
            }
            if (!wrote)
            {
                var childEdit = EnumChildControls(dlg.Hwnd).FirstOrDefault(c => c.ClassName.Contains("Edit", StringComparison.OrdinalIgnoreCase));
                if (childEdit.Hwnd != IntPtr.Zero)
                {
                    SendMessage(childEdit.Hwnd, WM_SETTEXT, IntPtr.Zero, groupName);
                    wrote = true;
                    logs.Add($"已通过 WM_SETTEXT 填入变量组名: {groupName}");
                }
                else
                {
                    RunClipboardOnSta(() => { Clipboard.SetText(groupName, TextDataFormat.UnicodeText); return true; });
                    SetForegroundWindow(dlg.Hwnd);
                    Thread.Sleep(100);
                    if (editEl is not null)
                    {
                        ClickElementCenter(editEl);
                        Thread.Sleep(80);
                    }
                    SendKeys.SendWait("^a");
                    Thread.Sleep(50);
                    SendKeys.SendWait("^v");
                    wrote = true;
                    logs.Add($"已通过剪贴板粘贴变量组名: {groupName}");
                }
            }

            Thread.Sleep(150);
            var (_, btns) = ReadWin32DialogInfo(dlg.Hwnd);
            if (!ClickWin32MatchingButton(btns, "确定", "OK"))
            {
                SetForegroundWindow(dlg.Hwnd);
                Thread.Sleep(80);
                SendKeys.SendWait("{ENTER}");
            }

            WaitWindowClosed(dlg.Hwnd, timeoutMs: 3000);
            Thread.Sleep(300);

            // 检查是否出现重名或非法名错误提示框
            var errDlg = FindTopModalHwnd(proc.Id, mainHwnd, IntPtr.Zero);
            if (errDlg.Hwnd != IntPtr.Zero)
            {
                var (errTexts, errBtns) = ReadWin32DialogInfo(errDlg.Hwnd);
                ClickWin32MatchingButton(errBtns, "确定", "OK", "取消");
                return new { success = false, action = act, groupName, error = string.Join(" | ", errTexts), logs };
            }

            bool verified = FindProjectTreeItem(tree, "varGroup", groupName) is not null;
            return new { success = verified, action = act, groupName, alreadyExists = false, verified, logs };
        }

        if (act == "paste_tsv" || act == "clear_group")
        {
            var (varFormHwnd, isDocked, varFormEl, gridRect, openErr) = OpenVarGroupEditor(proc.Id, mainWin, groupName, logs);
            if (varFormHwnd == IntPtr.Zero || varFormEl is null || gridRect.IsEmpty)
                return new { success = false, action = act, groupName, error = openErr ?? "打开变量编辑视图失败", logs };

            var ignoreModalHwnd = isDocked ? IntPtr.Zero : varFormHwnd;

            if (act == "clear_group")
            {
                int deletedRows = 0;
                int clickX = (int)(gridRect.Left + Math.Min(230, Math.Max(195, gridRect.Width * 0.35)));
                int clickY = (int)(gridRect.Top + 30);

                for (int guard = 0; guard < 100; guard++)
                {
                    SetForegroundWindow(varFormHwnd);
                    Thread.Sleep(80);
                    ClickPoint(clickX, clickY);
                    Thread.Sleep(100);
                    SendKeys.SendWait("+{DELETE}");

                    var confirm = WaitTopModalHwnd(proc.Id, mainHwnd, ignoreModalHwnd, timeoutMs: 700);
                    if (confirm.Hwnd == IntPtr.Zero)
                    {
                        logs.Add($"第 {guard + 1} 轮未弹出删除确认框，表格已清空");
                        break;
                    }

                    var (cTexts, cBtns) = ReadWin32DialogInfo(confirm.Hwnd);
                    var cJoin = string.Join(" | ", cTexts);
                    if (cJoin.Contains("删除") || cJoin.Contains("Delete", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!ClickWin32MatchingButton(cBtns, "是", "Yes", "确定", "OK"))
                            SendKeys.SendWait("y");
                        WaitWindowClosed(confirm.Hwnd, timeoutMs: 2500);
                        deletedRows++;
                        Thread.Sleep(120);
                    }
                    else
                    {
                        logs.Add($"遇到非删除确认弹窗，已中止: {cJoin}");
                        break;
                    }
                }

                if (closeAfter && !isDocked) CloseVarEditorForm(proc.Id, logs);
                return new { success = true, action = act, groupName, deletedRows, isDocked, closed = closeAfter && !isDocked, logs };
            }

            // act == "paste_tsv"
            string payloadTsv = tsvText ?? "";
            if (string.IsNullOrEmpty(payloadTsv) && variables is not null && variables.Count > 0)
            {
                payloadTsv = IecXmlGenerator.GenerateVariablesTsv(variables, groupName, includeHeader: false, includeGroupColumn: false);
            }
            if (string.IsNullOrWhiteSpace(payloadTsv))
            {
                if (closeAfter && !isDocked) CloseVarEditorForm(proc.Id, logs);
                return new { success = false, action = act, groupName, error = "paste_tsv 需要提供 tsvText 或非空的 variables 数组", logs };
            }

            // 强制统一 Windows CRLF 换行，防止 KV STUDIO 把多行拼成一行
            payloadTsv = payloadTsv.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n");

            int rowIdx = Math.Max(0, startRowIndex);
            int targetX = (int)(gridRect.Left + Math.Min(230, Math.Max(195, gridRect.Width * 0.35)));
            int targetY = (int)(gridRect.Top + 30 + rowIdx * 18);

            RunClipboardOnSta(() => { Clipboard.SetText(payloadTsv, TextDataFormat.UnicodeText); return true; });
            SetForegroundWindow(varFormHwnd);
            Thread.Sleep(100);
            ClickPoint(targetX, targetY);
            Thread.Sleep(120);
            SendKeys.SendWait("^v");
            Thread.Sleep(350);

            // 检查是否弹出粘贴错误弹窗
            var errDlg = WaitTopModalHwnd(proc.Id, mainHwnd, ignoreModalHwnd, timeoutMs: 800);
            if (errDlg.Hwnd != IntPtr.Zero)
            {
                var (errTexts, errBtns) = ReadWin32DialogInfo(errDlg.Hwnd);
                var errMsg = string.Join(" | ", errTexts);
                ClickWin32MatchingButton(errBtns, "确定", "OK", "取消");
                WaitWindowClosed(errDlg.Hwnd, timeoutMs: 2000);
                if (closeAfter && !isDocked) CloseVarEditorForm(proc.Id, logs);
                return new { success = false, action = act, groupName, error = $"粘贴触发弹窗: {errMsg}", logs };
            }

            if (closeAfter && !isDocked) CloseVarEditorForm(proc.Id, logs);
            int lineCount = payloadTsv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length;
            logs.Add($"已成功向 '{groupName}' 粘贴 {lineCount} 行变量定义 (isDocked={isDocked})");
            return new { success = true, action = act, groupName, pastedLines = lineCount, isDocked, closed = closeAfter && !isDocked, logs };
        }

        return new { success = false, error = $"不支持的 action: '{action}'（支持 create / paste_tsv / clear_group / close_editor）" };
    });

    /// <summary>
    /// 通过「文件 -> 助记符列表 -> 保存」一键导出当前工程 UTF-16LE 助记符文件 (.mnm) 到指定文件夹，
    /// 用于将现场手动修改的 ST 代码反向同步回本地 .st 源码主本。
    /// 注：KV STUDIO 导出助记符采用「选择注释类型 -> 浏览文件夹(SHBrowseForFolder)」，会按模块分别生成 *.mnm。
    /// </summary>
    public object ExportMnemonic(string outputPath, bool overwriteExisting = true) => RunOnMta(() =>
    {
        if (string.IsNullOrWhiteSpace(outputPath))
            return (object)new { success = false, error = "outputPath 不能为空" };

        var fullPath = Path.GetFullPath(outputPath);
        // 兼容传入具体 .mnm 文件路径或目录路径：统一取目录作为 KV STUDIO 助记符输出文件夹
        string targetDir = fullPath.EndsWith(".mnm", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(fullPath)!
            : fullPath;
        Directory.CreateDirectory(targetDir);

        var logs = new List<string>();
        if (overwriteExisting)
        {
            foreach (var oldMnm in Directory.GetFiles(targetDir, "*.mnm"))
            {
                try { File.Delete(oldMnm); } catch { }
            }
        }

        var (proc, mainWin) = FindKvsMainWindow();
        var mainHwnd = new IntPtr(mainWin.Current.NativeWindowHandle);
        BringToForeground(mainWin);

        if (!InvokeExportMnemonicMenu(proc.Id, mainWin, logs))
            return new { success = false, error = "无法通过菜单打开「文件 -> 助记符列表 -> 保存」", logs };

        // 全自动推进弹窗链：「选择注释类型」->「浏览文件夹」->(可选覆盖提示)->「保存了助记符表。」
        var sw = Stopwatch.StartNew();
        bool folderSubmitted = false;
        bool exportCompleted = false;
        while (sw.ElapsedMilliseconds < 15000)
        {
            var dlg = WaitTopModalHwnd(proc.Id, mainHwnd, IntPtr.Zero, timeoutMs: 800);
            if (dlg.Hwnd == IntPtr.Zero)
            {
                if (exportCompleted) break;
                continue;
            }

            var (texts, btns) = ReadWin32DialogInfo(dlg.Hwnd);
            var joined = string.Join(" | ", texts);
            var dlgChildren = EnumChildControls(dlg.Hwnd);

            // 1. 导出完成提示框：「保存了助记符表。」
            if (joined.Contains("保存了助记符") || joined.Contains("已保存") || joined.Contains("完成"))
            {
                logs.Add($"导出完成弹窗: '{dlg.Title}' | '{joined}'");
                if (!ClickWin32MatchingButton(btns, "确定", "OK"))
                    SendKeys.SendWait("{ENTER}");
                WaitWindowClosed(dlg.Hwnd, timeoutMs: 2500);
                exportCompleted = true;
                break;
            }

            // 2. 「浏览文件夹」(SHBrowseForFolder) 对话框：向文件夹 Edit 控件写入目标目录并点确定
            if (!folderSubmitted && (dlg.Title.Contains("浏览文件夹") || dlg.Title.Contains("Browse") || joined.Contains("输出文件夹")))
            {
                var edit = dlgChildren.FirstOrDefault(c => c.ClassName.Equals("Edit", StringComparison.OrdinalIgnoreCase));
                if (edit.Hwnd != IntPtr.Zero)
                {
                    SetForegroundWindow(dlg.Hwnd);
                    Thread.Sleep(100);
                    SendMessage(edit.Hwnd, WM_SETTEXT, IntPtr.Zero, targetDir);
                    logs.Add($"已向「浏览文件夹」写入目标目录: {targetDir}");
                    Thread.Sleep(150);
                }
                else
                {
                    logs.Add("警告：「浏览文件夹」中未找到 Edit 控件，将使用当前默认目录");
                }

                if (!ClickWin32MatchingButton(btns, "确定", "OK"))
                    SendKeys.SendWait("{ENTER}");
                WaitWindowClosed(dlg.Hwnd, timeoutMs: 3000);
                folderSubmitted = true;
                Thread.Sleep(250);
                continue;
            }

            // 3. 常规保存文件对话框（万一某些版本走 SaveFileDialog）
            bool hasFileNameEdit = dlgChildren.Any(c =>
                c.ClassName.Equals("Edit", StringComparison.OrdinalIgnoreCase) && c.CtrlId == CMB_FILENAME_ID);
            if (!folderSubmitted && hasFileNameEdit)
            {
                logs.Add($"保存文件对话框出现: '{dlg.Title}'");
                FillWin32OpenFileDialogAndConfirm(dlg.Hwnd, fullPath, logs);
                WaitWindowClosed(dlg.Hwnd, timeoutMs: 3000);
                folderSubmitted = true;
                Thread.Sleep(250);
                continue;
            }

            // 4. 中间前置/覆盖确认弹窗（如「选择注释类型」、文件覆盖确认等）
            logs.Add($"处理弹窗: '{dlg.Title}' | '{joined}'");
            if (!ClickWin32MatchingButton(btns, "OK", "确定", "是", "Yes"))
            {
                SetForegroundWindow(dlg.Hwnd);
                Thread.Sleep(80);
                SendKeys.SendWait("{ENTER}");
            }
            WaitWindowClosed(dlg.Hwnd, timeoutMs: 2500);
            Thread.Sleep(250);
        }

        var files = Directory.GetFiles(targetDir, "*.mnm")
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .Select(f =>
            {
                var fi = new FileInfo(f);
                return new { fileName = fi.Name, path = fi.FullName, sizeBytes = fi.Length };
            })
            .ToList();

        return new
        {
            success = exportCompleted && files.Count > 0,
            outputDirectory = targetDir,
            fileCount = files.Count,
            exportedFiles = files,
            logs
        };
    });

    /// <summary>
    /// 通过「CPU 系统设定 -> 程序设定 -> 模块的执行顺序设定」自动调整「每次扫描执行型模块」的扫描执行顺序。
    /// 算法：先从左侧工程树精确读取当前模块列表，再在模块顺序表的 _grid 中全程使用键盘 {UP}/{DOWN} 选行 + Alt+U(%u) 上移，
    /// 免疫高 DPI 缩放、长列表滚动条截断与按钮失焦，支持全量排序或仅指定排在最前面的子集。
    /// </summary>
    public object SetModuleExecutionOrder(List<string> orderedModules, bool buildAfterReorder = false) => RunOnMta(() =>
    {
        var logs = new List<string>();
        if (orderedModules is null || orderedModules.Count == 0)
            return (object)new { success = false, error = "orderedModules 不能为空" };

        var (proc, mainWin) = FindKvsMainWindow();
        var mainHwnd = new IntPtr(mainWin.Current.NativeWindowHandle);
        BringToForeground(mainWin);

        var tree = WalkFindFirst(mainWin, e => e.Current.AutomationId == "ProjectTreeView", maxDepth: 12);
        if (tree is null)
            return new { success = false, error = "未找到 ProjectTreeView", logs };

        // 1. 从工程树读取当前「每次扫描执行型模块」的精确顺序
        var curOrder = ReadScanModuleOrder(tree, logs);
        if (curOrder.Count == 0)
            return new { success = false, error = "未能从工程树读取到「每次扫描执行型模块」列表", logs };

        // 2. 校验并构造完整目标序列（去重，未指定模块保留原有相对顺序接在末尾）
        var missing = new List<string>();
        var desiredHead = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in orderedModules)
        {
            var req = ExtractPureTreeItemName(raw);
            if (string.IsNullOrWhiteSpace(req) || !seen.Add(req)) continue;
            var matched = curOrder.FirstOrDefault(m => m.Equals(req, StringComparison.OrdinalIgnoreCase));
            if (matched is null)
                missing.Add(req);
            else
                desiredHead.Add(matched);
        }

        if (missing.Count > 0)
        {
            return new
            {
                success = false,
                error = $"以下模块在「每次扫描执行型模块」中不存在: {string.Join(", ", missing)}",
                currentOrder = curOrder,
                missingModules = missing,
                logs
            };
        }

        var finalTarget = new List<string>(desiredHead);
        foreach (var m in curOrder)
        {
            if (!finalTarget.Any(x => x.Equals(m, StringComparison.OrdinalIgnoreCase)))
                finalTarget.Add(m);
        }

        var beforeOrder = new List<string>(curOrder);
        if (curOrder.SequenceEqual(finalTarget, StringComparer.OrdinalIgnoreCase))
        {
            logs.Add("当前模块执行顺序已与目标完全一致，无需调整。");
            BuildResult? noopBuild = buildAfterReorder ? BuildAndGetOutput() : null;
            return new
            {
                success = noopBuild is null ? true : noopBuild.Passed,
                changed = false,
                beforeOrder,
                afterOrder = curOrder,
                buildResult = noopBuild,
                logs
            };
        }

        // 3. 双击工程树顶层「CPU 系统设定」打开 CpuSystemSettingForm（比右键菜单更稳且跨版本统一）
        var cpuSettingNode = GetDirectChildren(tree).FirstOrDefault(n =>
            Safe(() => n.Current.ControlType) == ControlType.TreeItem &&
            (Safe(() => n.Current.Name) ?? "").Contains("CPU 系统设定", StringComparison.OrdinalIgnoreCase));
        if (cpuSettingNode is null)
            return new { success = false, error = "工程树中未找到「CPU 系统设定」节点", logs };

        if (cpuSettingNode.TryGetCurrentPattern(ScrollItemPattern.Pattern, out var scObj) && scObj is ScrollItemPattern sc)
        {
            Safe(() => sc.ScrollIntoView());
            Thread.Sleep(120);
        }

        var nodeRect = Safe(() => cpuSettingNode.Current.BoundingRectangle);
        var treeRect = Safe(() => tree.Current.BoundingRectangle);
        if (nodeRect.IsEmpty)
            return new { success = false, error = "无法获取「CPU 系统设定」节点屏幕坐标", logs };

        int ncx = (int)(nodeRect.Left + Math.Min(40, Math.Max(14, nodeRect.Width / 2)));
        int ncy = (int)(nodeRect.Top + nodeRect.Height / 2);
        if (!treeRect.IsEmpty)
        {
            ncx = (int)Math.Clamp(ncx, treeRect.Left + 15, treeRect.Right - 24);
            ncy = (int)Math.Clamp(ncy, treeRect.Top + 6, treeRect.Bottom - 6);
        }

        DoubleClickPoint(ncx, ncy);
        logs.Add($"已双击「CPU 系统设定」({ncx},{ncy})");

        var dlg = WaitTopModalHwnd(proc.Id, mainHwnd, IntPtr.Zero, timeoutMs: 5000,
            filter: (_, _, title) => title.Contains("CPU 系统设定", StringComparison.OrdinalIgnoreCase));
        if (dlg.Hwnd == IntPtr.Zero)
            return new { success = false, error = "未检测到「CPU 系统设定」对话框", logs };

        SetForegroundWindow(dlg.Hwnd);
        Thread.Sleep(250);

        var dlgEl = Safe(() => AutomationElement.FromHandle(dlg.Hwnd));
        if (dlgEl is null)
            return new { success = false, error = "无法获取「CPU 系统设定」UIA 对象", logs };

        // 4. 确保左侧树选中「模块的执行顺序设定」并定位 ModuleIndexPage -> _grid
        var orderTreeItem = WalkFindFirst(dlgEl, e =>
            e.Current.ControlType == ControlType.TreeItem &&
            (e.Current.Name ?? "").Contains("模块的执行顺序设定", StringComparison.OrdinalIgnoreCase),
            maxDepth: 8);
        if (orderTreeItem is not null)
        {
            ClickElementCenter(orderTreeItem);
            Thread.Sleep(250);
            logs.Add("已选中左侧「模块的执行顺序设定」页");
        }

        var pageEl = WalkFindFirst(dlgEl, e => e.Current.AutomationId == "ModuleIndexPage", maxDepth: 10) ?? dlgEl;
        var gridEl = WalkFindFirst(pageEl, e => e.Current.AutomationId == "_grid", maxDepth: 6);
        if (gridEl is null)
            return new { success = false, error = "「模块的执行顺序设定」页中未找到 _grid 表格控件", logs };

        var gRect = Safe(() => gridEl.Current.BoundingRectangle);
        if (gRect.IsEmpty || gRect.Width < 80 || gRect.Height < 40)
            return new { success = false, error = "无法获取 _grid 有效屏幕坐标", logs };

        // 5. 点击 _grid 第 0 行（表头下方约 32px）锁定键盘焦点到第 0 行
        int firstRowX = (int)(gRect.Left + Math.Min(110, gRect.Width * 0.35));
        int firstRowY = (int)(gRect.Top + 32);
        ClickPoint(firstRowX, firstRowY);
        Thread.Sleep(150);
        // 保险：发送 Home/Ctrl+Home 或确保光标在第 0 行
        logs.Add($"已点击 _grid 第 1 行 ({firstRowX},{firstRowY})，开始执行插入重排 ({curOrder.Count} 个模块)");

        var workOrder = new List<string>(curOrder);
        int cursor = 0;
        int totalUpPresses = 0;

        for (int targetIdx = 0; targetIdx < finalTarget.Count; targetIdx++)
        {
            var want = finalTarget[targetIdx];
            int curIdx = workOrder.FindIndex(m => m.Equals(want, StringComparison.OrdinalIgnoreCase));
            if (curIdx < 0 || curIdx == targetIdx) continue;

            // 将焦点行从 cursor 移动到 curIdx
            int delta = curIdx - cursor;
            if (delta > 0)
            {
                for (int k = 0; k < delta; k++)
                {
                    SendKeys.SendWait("{DOWN}");
                    Thread.Sleep(30);
                }
            }
            else if (delta < 0)
            {
                for (int k = 0; k < -delta; k++)
                {
                    SendKeys.SendWait("{UP}");
                    Thread.Sleep(30);
                }
            }
            cursor = curIdx;
            Thread.Sleep(40);

            // 连续按 Alt+U（向上(U)）将目标行上移至 targetIdx（焦点随之移动，且不离开 _grid）
            int stepsUp = curIdx - targetIdx;
            for (int s = 0; s < stepsUp; s++)
            {
                SendKeys.SendWait("%u");
                Thread.Sleep(45);
                totalUpPresses++;
            }

            // 同步更新内存模拟序列与当前光标位置
            var moved = workOrder[curIdx];
            workOrder.RemoveAt(curIdx);
            workOrder.Insert(targetIdx, moved);
            cursor = targetIdx;
        }

        logs.Add($"重排按键完成：累计执行向上(Alt+U) {totalUpPresses} 次");
        Thread.Sleep(150);

        // 6. 点击 OK 保存并关闭「CPU 系统设定」
        var (_, dlgBtns) = ReadWin32DialogInfo(dlg.Hwnd);
        if (!ClickWin32MatchingButton(dlgBtns, "OK", "确定"))
        {
            var okEl = WalkFindFirst(dlgEl, e => e.Current.AutomationId == "_buttonOK", maxDepth: 5);
            if (okEl is not null) ClickElementCenter(okEl);
            else SendKeys.SendWait("{ENTER}");
        }
        WaitWindowClosed(dlg.Hwnd, timeoutMs: 4000);
        Thread.Sleep(300);

        // 7. 回读工程树核验最终实际顺序
        var actualOrder = ReadScanModuleOrder(tree, logs);
        bool exactMatch = actualOrder.SequenceEqual(finalTarget, StringComparer.OrdinalIgnoreCase);
        logs.Add(exactMatch
            ? $"顺序核验通过：全部 {actualOrder.Count} 个模块与目标完全一致"
            : $"[警告] 最终顺序与目标存在差异，实际=[{string.Join(", ", actualOrder)}]");

        BuildResult? buildRes = null;
        if (buildAfterReorder && exactMatch)
        {
            buildRes = BuildAndGetOutput();
        }

        return new
        {
            success = exactMatch && (buildRes is null || buildRes.Passed),
            changed = true,
            exactMatch,
            totalUpPresses,
            beforeOrder,
            targetOrder = finalTarget,
            afterOrder = actualOrder,
            buildResult = buildRes,
            logs
        };
    });

    /// <summary>
    /// 通过左侧工程树「单元配置 -> [0] KV-X... -> EtherCAT」右键菜单自动导入或导出 EtherCAT/运动设定 XML 文件（如 axis.xml）。
    /// </summary>
    public object ManageEtherCatConfig(string action, string filePath, bool overwriteExisting = true, int timeoutSeconds = 30) => RunOnMta(() =>
    {
        var logs = new List<string>();
        var act = (action ?? "").Trim().ToLowerInvariant();
        if (act != "import" && act != "export")
            return (object)new { success = false, error = "action 必须为 'import' 或 'export'" };

        if (string.IsNullOrWhiteSpace(filePath))
            return new { success = false, error = "filePath 不能为空" };

        var fullPath = Path.GetFullPath(filePath);
        if (act == "import" && !File.Exists(fullPath))
            return new { success = false, error = $"待导入文件不存在: {fullPath}" };

        if (act == "export")
        {
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            if (overwriteExisting && File.Exists(fullPath))
            {
                try { File.Delete(fullPath); } catch { }
            }
        }

        var (proc, mainWin) = FindKvsMainWindow();
        var mainHwnd = new IntPtr(mainWin.Current.NativeWindowHandle);
        BringToForeground(mainWin);

        var tree = WalkFindFirst(mainWin, e => e.Current.AutomationId == "ProjectTreeView", maxDepth: 12);
        if (tree is null)
            return new { success = false, error = "未找到 ProjectTreeView", logs };

        // 1. 定位并展开「单元配置 -> [0] KV-X... -> EtherCAT」
        var unitCfg = GetDirectChildren(tree).FirstOrDefault(n =>
            Safe(() => n.Current.ControlType) == ControlType.TreeItem &&
            (Safe(() => n.Current.Name) ?? "").Contains("单元配置", StringComparison.OrdinalIgnoreCase));
        if (unitCfg is null)
            return new { success = false, error = "工程树中未找到「单元配置」节点", logs };

        ExpandTreeItemIfCollapsed(unitCfg);

        var cpuNode = GetDirectChildren(unitCfg).FirstOrDefault(n =>
            Safe(() => n.Current.ControlType) == ControlType.TreeItem &&
            (Safe(() => n.Current.Name) ?? "").Contains("KV-X", StringComparison.OrdinalIgnoreCase))
            ?? GetDirectChildren(unitCfg).FirstOrDefault(n => Safe(() => n.Current.ControlType) == ControlType.TreeItem);
        if (cpuNode is null)
            return new { success = false, error = "「单元配置」下未找到 CPU 节点", logs };

        ExpandTreeItemIfCollapsed(cpuNode);

        var ecatNode = GetDirectChildren(cpuNode).FirstOrDefault(n =>
            Safe(() => n.Current.ControlType) == ControlType.TreeItem &&
            (Safe(() => n.Current.Name) ?? "").Equals("EtherCAT", StringComparison.OrdinalIgnoreCase));
        if (ecatNode is null)
            return new { success = false, error = $"CPU 节点 '{Safe(() => cpuNode.Current.Name)}' 下未找到 'EtherCAT' 节点", logs };

        // 滚入可视区域并确保获取非空矩形
        if (ecatNode.TryGetCurrentPattern(ScrollItemPattern.Pattern, out var scObj) && scObj is ScrollItemPattern sc)
        {
            Safe(() => sc.ScrollIntoView());
            Thread.Sleep(150);
        }

        var eRect = Safe(() => ecatNode.Current.BoundingRectangle);
        var tRect = Safe(() => tree.Current.BoundingRectangle);
        if (eRect.IsEmpty && !tRect.IsEmpty)
        {
            // 若 ScrollItemPattern 未生效，向上滚到工程树顶部兜底
            int tx = (int)(tRect.Left + tRect.Width / 2);
            int ty = (int)(tRect.Top + 120);
            SetCursorPos(tx, ty);
            mouse_event(MOUSEEVENTF_WHEEL, 0, 0, unchecked((uint)2400), UIntPtr.Zero);
            Thread.Sleep(250);
            eRect = Safe(() => ecatNode.Current.BoundingRectangle);
        }

        if (eRect.IsEmpty)
            return new { success = false, error = "无法获取「EtherCAT」节点的屏幕坐标", logs };

        int ecx = (int)(eRect.Left + Math.Min(35, Math.Max(14, eRect.Width / 2)));
        int ecy = (int)(eRect.Top + eRect.Height / 2);
        if (!tRect.IsEmpty)
        {
            ecx = (int)Math.Clamp(ecx, tRect.Left + 15, tRect.Right - 24);
            ecy = (int)Math.Clamp(ecy, tRect.Top + 6, tRect.Bottom - 6);
        }

        // 2. 右键点击「EtherCAT」并触发「导入(I)」或「导出(E)」
        RightClickPoint(ecx, ecy);
        Thread.Sleep(280);
        logs.Add($"已右键点击「EtherCAT」({ecx},{ecy})");

        // 查找右键浮窗菜单矩形（WinForms 自绘 3 项：打开(O) / 导入(I) / 导出(E)）
        var popupMenu = EnumTopWindows((wPid, cls, title) =>
            wPid == (uint)proc.Id &&
            string.IsNullOrEmpty(title) &&
            cls.Contains("WindowsForms10.Window.20808", StringComparison.OrdinalIgnoreCase)).FirstOrDefault();

        if (popupMenu.Hwnd != IntPtr.Zero && GetWindowRect(popupMenu.Hwnd, out var mRect))
        {
            int mw = mRect.Right - mRect.Left;
            int mh = mRect.Bottom - mRect.Top;
            int mx = mRect.Left + mw / 2;
            // 3 项布局（含分隔线）：导入(I) 位于约 56% 高度，导出(E) 位于约 84% 高度
            int my = act == "import"
                ? mRect.Top + (int)(mh * 0.56)
                : mRect.Top + (int)(mh * 0.84);
            ClickPoint(mx, my);
            logs.Add($"已点击右键菜单 '{(act == "import" ? "导入(I)" : "导出(E)")}' ({mx},{my})");
        }
        else
        {
            // 兜底：直接发菜单加速键 i / e
            SendKeys.SendWait(act == "import" ? "i" : "e");
            logs.Add($"未捕获菜单浮窗矩形，已发送快捷键 '{(act == "import" ? "i" : "e")}'");
        }

        // 3. 推进文件选择框与后续确认/提示弹窗（等待菜单阴影完全消散）
        Thread.Sleep(250);
        var handledDialogs = new List<object>();
        var sw = Stopwatch.StartNew();
        int maxMs = Math.Clamp(timeoutSeconds, 5, 180) * 1000;
        bool fileDialogSubmitted = false;
        bool finished = false;
        string? errorMsg = null;

        while (sw.ElapsedMilliseconds < maxMs)
        {
            var dlg = WaitTopModalHwnd(proc.Id, mainHwnd, IntPtr.Zero, timeoutMs: 800);
            if (dlg.Hwnd == IntPtr.Zero)
            {
                if (fileDialogSubmitted)
                {
                    if (act == "export" && File.Exists(fullPath) && new FileInfo(fullPath).Length > 0)
                    {
                        finished = true;
                        break;
                    }
                    // 导入大文件（如 5MB axis.xml）期间可能短暂无弹窗或已完成，连续 1.5s 无窗且已提交即判完成
                    Thread.Sleep(500);
                    var probe = WaitTopModalHwnd(proc.Id, mainHwnd, IntPtr.Zero, timeoutMs: 1000);
                    if (probe.Hwnd == IntPtr.Zero)
                    {
                        finished = true;
                        break;
                    }
                    dlg = probe;
                }
                else
                {
                    continue;
                }
            }

            var (texts, btns) = ReadWin32DialogInfo(dlg.Hwnd);
            var joined = string.Join(" | ", texts);
            var dlgChildren = EnumChildControls(dlg.Hwnd);

            // A. 标准 #32770 打开/保存文件对话框
            bool isFileDlg = !fileDialogSubmitted && (
                dlg.Title.Contains("选择导入", StringComparison.OrdinalIgnoreCase) ||
                dlg.Title.Contains("导入", StringComparison.OrdinalIgnoreCase) ||
                dlg.Title.Contains("导出", StringComparison.OrdinalIgnoreCase) ||
                dlg.Title.Contains("保存", StringComparison.OrdinalIgnoreCase) ||
                dlgChildren.Any(c => c.ClassName.Equals("Edit", StringComparison.OrdinalIgnoreCase) && c.CtrlId == CMB_FILENAME_ID));

            if (isFileDlg)
            {
                logs.Add($"文件对话框出现: '{dlg.Title}' (0x{dlg.Hwnd.ToInt64():X})");
                FillWin32OpenFileDialogAndConfirm(dlg.Hwnd, fullPath, logs);
                WaitWindowClosed(dlg.Hwnd, timeoutMs: 4000);
                fileDialogSubmitted = true;
                Thread.Sleep(300);
                continue;
            }

            handledDialogs.Add(new { title = dlg.Title, text = joined, buttons = btns.Select(b => b.Text).ToList() });
            logs.Add($"弹窗: '{dlg.Title}' | '{joined}'");

            // B. 明确的失败/空节点提示（如「不存在可导出的节点。」、「无法导入」、「失败」、「不支持」）
            if (joined.Contains("不存在") || joined.Contains("无法") || joined.Contains("失败") ||
                joined.Contains("错误") || joined.Contains("不支持") || joined.Contains("无效"))
            {
                errorMsg = string.IsNullOrWhiteSpace(joined) ? dlg.Title : joined;
                if (!ClickWin32MatchingButton(btns, "确定", "OK", "关闭", "取消"))
                    SendKeys.SendWait("{ENTER}");
                WaitWindowClosed(dlg.Hwnd, timeoutMs: 2500);
                break;
            }

            // C. 完成提示
            if (joined.Contains("完成") || joined.Contains("已导入") || joined.Contains("已导出"))
            {
                if (!ClickWin32MatchingButton(btns, "确定", "OK"))
                    SendKeys.SendWait("{ENTER}");
                WaitWindowClosed(dlg.Hwnd, timeoutMs: 2500);
                finished = true;
                break;
            }

            // D. 覆盖/继续确认框
            if (overwriteExisting)
            {
                if (!ClickWin32MatchingButton(btns, "是", "Yes", "覆盖", "确定", "OK", "延续"))
                    SendKeys.SendWait("{ENTER}");
            }
            else
            {
                if (!ClickWin32MatchingButton(btns, "否", "No", "取消", "Cancel"))
                    SendKeys.SendWait("{ESC}");
                errorMsg = $"用户设置不覆盖，已取消弹窗: {joined}";
                WaitWindowClosed(dlg.Hwnd, timeoutMs: 2500);
                break;
            }

            WaitWindowClosed(dlg.Hwnd, timeoutMs: 3000);
            Thread.Sleep(250);
        }

        bool ok = errorMsg is null && finished && (act == "import" || File.Exists(fullPath));
        long? exportedBytes = act == "export" && File.Exists(fullPath) ? new FileInfo(fullPath).Length : null;
        return new
        {
            success = ok,
            action = act,
            filePath = fullPath,
            exportedBytes,
            error = errorMsg,
            handledDialogs,
            logs
        };
    });

    /// <summary>
    /// 批量修改 KV STUDIO「单元配置 -> [0] KV-X... -> 运动设定 -> 轴设定」下指定轴号的名称（支持中文/英文/数字/下划线）。
    /// 策略：优先对工程树节点「轴N:...」右键后发加速键 'p' 打开 AxisPropertyForm（不打开多余编辑 Tab），
    /// 若菜单未响应则自动降级为双击打开轴 Tab 并点击 _buttonEditAxisProperty(...)；通过 ValuePattern / WM_SETTEXT 写入 _axisNameTextBox 后点 OK 并回读树节点核验。
    /// </summary>
    public object RenameMotionAxes(List<(int AxisNo, string NewName)> items) => RunOnMta(() =>
    {
        var logs = new List<string>();
        if (items is null || items.Count == 0)
            return (object)new { success = false, error = "axes 列表不能为空" };

        var (proc, mainWin) = FindKvsMainWindow();
        var mainHwnd = new IntPtr(mainWin.Current.NativeWindowHandle);
        BringToForeground(mainWin);

        var tree = WalkFindFirst(mainWin, e => e.Current.AutomationId == "ProjectTreeView", maxDepth: 12);
        if (tree is null)
            return new { success = false, error = "未找到 ProjectTreeView", logs };

        // 1. 逐级定位并展开「单元配置 -> [0] KV-X... -> 运动设定 -> 轴设定」
        var unitCfg = GetDirectChildren(tree).FirstOrDefault(n =>
            Safe(() => n.Current.ControlType) == ControlType.TreeItem &&
            (Safe(() => n.Current.Name) ?? "").Contains("单元配置", StringComparison.OrdinalIgnoreCase));
        if (unitCfg is null)
            return new { success = false, error = "工程树中未找到「单元配置」节点", logs };
        ExpandTreeItemIfCollapsed(unitCfg);

        var cpuNode = GetDirectChildren(unitCfg).FirstOrDefault(n =>
            Safe(() => n.Current.ControlType) == ControlType.TreeItem &&
            (Safe(() => n.Current.Name) ?? "").Contains("KV-X", StringComparison.OrdinalIgnoreCase))
            ?? GetDirectChildren(unitCfg).FirstOrDefault(n => Safe(() => n.Current.ControlType) == ControlType.TreeItem);
        if (cpuNode is null)
            return new { success = false, error = "「单元配置」下未找到 CPU 节点", logs };
        ExpandTreeItemIfCollapsed(cpuNode);

        var motionNode = GetDirectChildren(cpuNode).FirstOrDefault(n =>
            Safe(() => n.Current.ControlType) == ControlType.TreeItem &&
            (Safe(() => n.Current.Name) ?? "").Contains("运动设定", StringComparison.OrdinalIgnoreCase));
        if (motionNode is null)
            return new { success = false, error = "CPU 节点下未找到「运动设定」节点", logs };
        ExpandTreeItemIfCollapsed(motionNode);

        var axisRoot = GetDirectChildren(motionNode).FirstOrDefault(n =>
            Safe(() => n.Current.ControlType) == ControlType.TreeItem &&
            (Safe(() => n.Current.Name) ?? "").Contains("轴设定", StringComparison.OrdinalIgnoreCase));
        if (axisRoot is null)
            return new { success = false, error = "「运动设定」下未找到「轴设定」节点", logs };
        ExpandTreeItemIfCollapsed(axisRoot);
        Thread.Sleep(150);

        var results = new List<object>();
        int renamedCount = 0;
        int skippedCount = 0;
        int failedCount = 0;

        foreach (var (axisNo, rawNewName) in items)
        {
            var newName = (rawNewName ?? "").Trim();
            if (axisNo <= 0 || string.IsNullOrWhiteSpace(newName))
            {
                failedCount++;
                results.Add(new { axisNo, newName, status = "failed", error = "轴号必须 > 0 且新名称不能为空" });
                continue;
            }

            string prefix = $"轴{axisNo}:";
            var axisNode = GetDirectChildren(axisRoot).FirstOrDefault(n =>
                Safe(() => n.Current.ControlType) == ControlType.TreeItem &&
                (Safe(() => n.Current.Name) ?? "").StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

            if (axisNode is null)
            {
                failedCount++;
                results.Add(new { axisNo, newName, status = "failed", error = $"「轴设定」下未找到前缀为 '{prefix}' 的节点" });
                continue;
            }

            var beforeLabel = (Safe(() => axisNode.Current.Name) ?? "").Trim();
            var expectedLabel = $"{prefix}{newName}";
            if (beforeLabel.Equals(expectedLabel, StringComparison.Ordinal))
            {
                skippedCount++;
                results.Add(new { axisNo, before = beforeLabel, after = beforeLabel, status = "unchanged" });
                continue;
            }

            // 滚入可视区并计算点击坐标
            if (axisNode.TryGetCurrentPattern(ScrollItemPattern.Pattern, out var scObj) && scObj is ScrollItemPattern sc)
            {
                Safe(() => sc.ScrollIntoView());
                Thread.Sleep(80);
            }
            var aRect = Safe(() => axisNode.Current.BoundingRectangle);
            var tRect = Safe(() => tree.Current.BoundingRectangle);
            if (aRect.IsEmpty)
            {
                failedCount++;
                results.Add(new { axisNo, before = beforeLabel, newName, status = "failed", error = "无法获取轴节点屏幕坐标" });
                continue;
            }

            int ax = (int)(aRect.Left + Math.Min(35, Math.Max(14, aRect.Width / 2)));
            int ay = (int)(aRect.Top + aRect.Height / 2);
            if (!tRect.IsEmpty)
            {
                ax = (int)Math.Clamp(ax, tRect.Left + 15, tRect.Right - 24);
                ay = (int)Math.Clamp(ay, tRect.Top + 6, tRect.Bottom - 6);
            }

            // 1. 先左键单击选中该轴节点（KV STUDIO 工程树右键不会自动切换当前选中项，必须先选中再右键）
            ClickPoint(ax, ay);
            Thread.Sleep(100);

            // 2. 右键点击该轴节点，捕获右键浮窗菜单并精准点击第 5 项「属性(P)」(约 38.8% 高度)
            RightClickPoint(ax, ay);
            Thread.Sleep(240);

            var popupMenu = EnumTopWindows((wPid, cls, title) =>
                wPid == (uint)proc.Id &&
                string.IsNullOrEmpty(title) &&
                cls.Contains("WindowsForms10.Window.20808", StringComparison.OrdinalIgnoreCase)).FirstOrDefault();

            if (popupMenu.Hwnd != IntPtr.Zero && GetWindowRect(popupMenu.Hwnd, out var mRect))
            {
                int mw = mRect.Right - mRect.Left;
                int mh = mRect.Bottom - mRect.Top;
                int mx = mRect.Left + mw / 2;
                int my = mRect.Top + (int)(mh * 0.388);
                ClickPoint(mx, my);
            }
            else
            {
                SendKeys.SendWait("p");
            }

            var dlg = WaitTopModalHwnd(proc.Id, mainHwnd, IntPtr.Zero, timeoutMs: 2500,
                filter: (_, _, title) => title.Contains("属性", StringComparison.OrdinalIgnoreCase));

            if (dlg.Hwnd == IntPtr.Zero)
            {
                SendKeys.SendWait("{ESC}");
                Thread.Sleep(100);
                failedCount++;
                results.Add(new { axisNo, before = beforeLabel, newName, status = "failed", error = "未能打开「属性」(AxisPropertyForm) 对话框" });
                continue;
            }

            SetForegroundWindow(dlg.Hwnd);
            Thread.Sleep(100);

            var dlgEl = Safe(() => AutomationElement.FromHandle(dlg.Hwnd));

            // 3. 硬性防串改核验：读取弹窗内「轴No.(N)」(_numericUpDownAxisNumber) 确认与目标 axisNo 严格一致
            int dlgAxisNo = -1;
            var numSpin = dlgEl is null
                ? null
                : WalkFindFirst(dlgEl, e => e.Current.AutomationId == "_numericUpDownAxisNumber", maxDepth: 6);
            if (numSpin is not null)
            {
                var numEdit = WalkFindFirst(numSpin, e => e.Current.ControlType == ControlType.Edit, maxDepth: 4) ?? numSpin;
                string rawNum = "";
                if (numEdit.TryGetCurrentPattern(ValuePattern.Pattern, out var nvpObj) && nvpObj is ValuePattern nvp)
                    rawNum = (Safe(() => nvp.Current.Value) ?? "").Trim();
                if (string.IsNullOrEmpty(rawNum))
                {
                    var nh = new IntPtr(Safe(() => numEdit.Current.NativeWindowHandle));
                    if (nh != IntPtr.Zero)
                    {
                        var sb = new System.Text.StringBuilder(64);
                        GetWindowText(nh, sb, sb.Capacity);
                        rawNum = sb.ToString().Trim();
                    }
                }
                int.TryParse(rawNum, out dlgAxisNo);
            }

            if (dlgAxisNo != axisNo)
            {
                SendKeys.SendWait("{ESC}");
                WaitWindowClosed(dlg.Hwnd, timeoutMs: 1500);
                failedCount++;
                logs.Add($"[防错拦截] 目标轴号={axisNo}，但属性弹窗轴号={dlgAxisNo}，已取消防串改");
                results.Add(new { axisNo, dlgAxisNo, before = beforeLabel, newName, status = "failed", error = $"属性弹窗轴号({dlgAxisNo})与目标轴号({axisNo})不一致，已拦截" });
                continue;
            }

            var nameBox = dlgEl is null
                ? null
                : WalkFindFirst(dlgEl, e => e.Current.AutomationId == "_axisNameTextBox", maxDepth: 6);

            if (nameBox is null)
            {
                SendKeys.SendWait("{ESC}");
                WaitWindowClosed(dlg.Hwnd, timeoutMs: 1500);
                failedCount++;
                results.Add(new { axisNo, before = beforeLabel, newName, status = "failed", error = "属性对话框中未找到 _axisNameTextBox" });
                continue;
            }

            // 优先通过 ValuePattern 写入（不污染剪贴板），否则退回 Win32 WM_SETTEXT
            bool wrote = false;
            if (nameBox.TryGetCurrentPattern(ValuePattern.Pattern, out var vpObj) && vpObj is ValuePattern vp)
            {
                try
                {
                    vp.SetValue(newName);
                    wrote = true;
                }
                catch { }
            }
            if (!wrote)
            {
                var boxHwnd = new IntPtr(Safe(() => nameBox.Current.NativeWindowHandle));
                if (boxHwnd != IntPtr.Zero)
                {
                    SendMessage(boxHwnd, WM_SETTEXT, IntPtr.Zero, newName);
                    wrote = true;
                }
            }
            Thread.Sleep(80);

            // 点击 OK 按钮
            var okEl = WalkFindFirst(dlgEl!, e => e.Current.AutomationId == "_buttonOk", maxDepth: 6);
            if (okEl is not null)
                ClickElementCenter(okEl);
            else
                SendKeys.SendWait("{ENTER}");

            Thread.Sleep(180);

            // 检查是否弹出非法名称/重名错误提示框
            var errDlg = WaitTopModalHwnd(proc.Id, mainHwnd, dlg.Hwnd, timeoutMs: 300);
            if (errDlg.Hwnd != IntPtr.Zero)
            {
                var (errTexts, errBtns) = ReadWin32DialogInfo(errDlg.Hwnd);
                var errMsg = string.Join(" | ", errTexts);
                if (!ClickWin32MatchingButton(errBtns, "确定", "OK"))
                    SendKeys.SendWait("{ENTER}");
                WaitWindowClosed(errDlg.Hwnd, timeoutMs: 1500);

                // 关闭原属性对话框
                if (IsWindowVisible(dlg.Hwnd))
                {
                    SetForegroundWindow(dlg.Hwnd);
                    Thread.Sleep(80);
                    SendKeys.SendWait("{ESC}");
                    WaitWindowClosed(dlg.Hwnd, timeoutMs: 1500);
                }
                failedCount++;
                logs.Add($"轴{axisNo} 改名失败: {errMsg}");
                results.Add(new { axisNo, before = beforeLabel, newName, status = "failed", error = errMsg });
                continue;
            }

            WaitWindowClosed(dlg.Hwnd, timeoutMs: 2500);
            Thread.Sleep(100);

            // 回读工程树核验新名称
            var afterNode = GetDirectChildren(axisRoot).FirstOrDefault(n =>
                Safe(() => n.Current.ControlType) == ControlType.TreeItem &&
                (Safe(() => n.Current.Name) ?? "").StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            var afterLabel = (Safe(() => afterNode?.Current.Name) ?? "").Trim();

            if (afterLabel.Equals(expectedLabel, StringComparison.Ordinal))
            {
                renamedCount++;
                results.Add(new { axisNo, before = beforeLabel, after = afterLabel, status = "renamed" });
            }
            else
            {
                failedCount++;
                results.Add(new { axisNo, before = beforeLabel, expected = expectedLabel, after = afterLabel, status = "mismatch" });
            }
        }

        logs.Add($"批量改名完成：成功 {renamedCount}，未变动 {skippedCount}，失败 {failedCount}");
        return new
        {
            success = failedCount == 0,
            total = items.Count,
            renamedCount,
            skippedCount,
            failedCount,
            results,
            logs
        };
    });

    /// <summary>
    /// 通过工程树「数据类型」右键「新建(R)...」打开 StructurePropertyForm，一键新建联合体(union)或结构体(struct)
    /// 并逐格通过剪贴板粘贴写入全部成员（完全免疫中文输入法与 IEC XML 不支持 UNION 的限制）。
    /// </summary>
    public object CreateDataType(string kind, string name, string? comment, List<(string Name, string DataType, string? Comment)> members) => RunOnMta(() =>
    {
        var logs = new List<string>();
        var k = (kind ?? "union").Trim().ToLowerInvariant();
        if (k != "union" && k != "struct")
            return (object)new { success = false, error = "kind 必须为 'union' 或 'struct'" };

        var typeName = (name ?? "").Trim();
        if (string.IsNullOrWhiteSpace(typeName))
            return new { success = false, error = "name 不能为空" };

        var (proc, mainWin) = FindKvsMainWindow();
        var mainHwnd = new IntPtr(mainWin.Current.NativeWindowHandle);
        BringToForeground(mainWin);

        var tree = WalkFindFirst(mainWin, e => e.Current.AutomationId == "ProjectTreeView", maxDepth: 12);
        if (tree is null)
            return new { success = false, error = "未找到 ProjectTreeView", logs };

        // 1. 定位工程树顶层「数据类型」节点
        var dtRoot = GetDirectChildren(tree).FirstOrDefault(n =>
            Safe(() => n.Current.ControlType) == ControlType.TreeItem &&
            ExtractPureTreeItemName(Safe(() => n.Current.Name) ?? "") == "数据类型");
        if (dtRoot is null)
            return new { success = false, error = "工程树中未找到「数据类型」节点", logs };

        // 先检查是否已存在同名数据类型
        ExpandTreeItemIfCollapsed(dtRoot);
        var existing = WalkFindFirst(dtRoot, e =>
            e.Current.ControlType == ControlType.TreeItem &&
            ExtractPureTreeItemName(e.Current.Name ?? "").Equals(typeName, StringComparison.OrdinalIgnoreCase),
            maxDepth: 3, maxNodes: 400);
        if (existing is not null)
            return new { success = false, error = $"数据类型 '{typeName}' 已存在，请先删除或更换名称", logs };

        if (dtRoot.TryGetCurrentPattern(ScrollItemPattern.Pattern, out var scObj) && scObj is ScrollItemPattern sc)
        {
            Safe(() => sc.ScrollIntoView());
            Thread.Sleep(120);
        }

        var dRect = Safe(() => dtRoot.Current.BoundingRectangle);
        var tRect = Safe(() => tree.Current.BoundingRectangle);
        if (dRect.IsEmpty)
            return new { success = false, error = "无法获取「数据类型」节点屏幕坐标", logs };

        int dx = (int)(dRect.Left + Math.Min(35, Math.Max(14, dRect.Width / 2)));
        int dy = (int)(dRect.Top + dRect.Height / 2);
        if (!tRect.IsEmpty)
        {
            dx = (int)Math.Clamp(dx, tRect.Left + 15, tRect.Right - 24);
            dy = (int)Math.Clamp(dy, tRect.Top + 6, tRect.Bottom - 6);
        }

        // 先左键选中再右键点击，捕获右键菜单浮窗并点击第 5 项「新建(R)...」(约 47.1% 高度)
        ClickPoint(dx, dy);
        Thread.Sleep(120);
        RightClickPoint(dx, dy);
        Thread.Sleep(260);
        logs.Add($"已右键点击「数据类型」({dx},{dy})");

        var popupMenu = EnumTopWindows((wPid, cls, title) =>
            wPid == (uint)proc.Id &&
            string.IsNullOrEmpty(title) &&
            cls.Contains("WindowsForms10.Window.20808", StringComparison.OrdinalIgnoreCase)).FirstOrDefault();

        if (popupMenu.Hwnd != IntPtr.Zero && GetWindowRect(popupMenu.Hwnd, out var mRect))
        {
            int mw = mRect.Right - mRect.Left;
            int mh = mRect.Bottom - mRect.Top;
            int mx = mRect.Left + mw / 2;
            int my = mRect.Top + (int)(mh * 0.471);
            ClickPoint(mx, my);
            logs.Add($"已点击右键菜单「新建(R)...」({mx},{my})");
        }
        else
        {
            SendKeys.SendWait("r");
            logs.Add("已发送快捷键 'r' 打开新建数据类型");
        }

        // 2. 等待「新建数据类型」(StructurePropertyForm) 弹出
        var dlg = WaitTopModalHwnd(proc.Id, mainHwnd, IntPtr.Zero, timeoutMs: 4000,
            filter: (_, _, title) => title.Contains("新建数据类型", StringComparison.OrdinalIgnoreCase));
        if (dlg.Hwnd == IntPtr.Zero)
            return new { success = false, error = "未能打开「新建数据类型」对话框", logs };

        SetForegroundWindow(dlg.Hwnd);
        Thread.Sleep(200);
        var dlgEl = Safe(() => AutomationElement.FromHandle(dlg.Hwnd));
        if (dlgEl is null)
            return new { success = false, error = "无法获取「新建数据类型」UIA 对象", logs };

        // 切换「数据类型(P)」下拉框为 联合体（默认是结构体；切到联合体后偏移量下拉框会隐藏）
        if (k == "union")
        {
            var typeCombo = WalkFindFirst(dlgEl, e => e.Current.AutomationId == "_comboBoxExDataType", maxDepth: 8);
            if (typeCombo is null)
                return new { success = false, error = "未找到 _comboBoxExDataType 下拉框", logs };

            ClickElementCenter(typeCombo);
            Thread.Sleep(180);
            SendKeys.SendWait("{DOWN}");
            Thread.Sleep(80);
            SendKeys.SendWait("{ENTER}");
            Thread.Sleep(180);

            var offsetStillVisible = WalkFindFirst(dlgEl, e => e.Current.AutomationId == "_comboBoxExStructureOffset", maxDepth: 8);
            if (offsetStillVisible is not null)
            {
                SendKeys.SendWait("{ESC}");
                WaitWindowClosed(dlg.Hwnd, timeoutMs: 1500);
                return new { success = false, error = "未能切换到「联合体」模式（偏移量控件仍可见）", logs };
            }
            logs.Add("已切换数据类型为「联合体」");
        }

        // 写入名称（通过 ValuePattern / WM_SETTEXT 直接替换默认的 NewDataType）
        var nameEdit = WalkFindFirst(dlgEl, e => e.Current.AutomationId == "_kvsTextBoxDataTypeName", maxDepth: 8);
        if (nameEdit is null)
            return new { success = false, error = "未找到 _kvsTextBoxDataTypeName 文本框", logs };

        SetEditTextDirect(nameEdit, typeName);
        Thread.Sleep(100);
        logs.Add($"已填写名称: {typeName}");

        if (!string.IsNullOrWhiteSpace(comment))
        {
            var cmtEdit = WalkFindFirst(dlgEl, e => e.Current.AutomationId == "_kvsTextBoxDefinitionComment", maxDepth: 8);
            if (cmtEdit is not null)
            {
                SetEditTextDirect(cmtEdit, comment.Trim());
                Thread.Sleep(80);
                logs.Add($"已填写注释: {comment.Trim()}");
            }
        }

        // 点击 OK 创建并打开编辑器 Tab
        var okEl = WalkFindFirst(dlgEl, e => e.Current.AutomationId == "_buttonOK", maxDepth: 6);
        if (okEl is not null) ClickElementCenter(okEl);
        else SendKeys.SendWait("{ENTER}");

        Thread.Sleep(250);
        var errDlg = WaitTopModalHwnd(proc.Id, mainHwnd, dlg.Hwnd, timeoutMs: 400);
        if (errDlg.Hwnd != IntPtr.Zero)
        {
            var (errTexts, errBtns) = ReadWin32DialogInfo(errDlg.Hwnd);
            var errMsg = string.Join(" | ", errTexts);
            if (!ClickWin32MatchingButton(errBtns, "确定", "OK")) SendKeys.SendWait("{ENTER}");
            WaitWindowClosed(errDlg.Hwnd, timeoutMs: 1500);
            if (IsWindowVisible(dlg.Hwnd))
            {
                SetForegroundWindow(dlg.Hwnd);
                SendKeys.SendWait("{ESC}");
                WaitWindowClosed(dlg.Hwnd, timeoutMs: 1500);
            }
            return new { success = false, error = $"创建数据类型失败: {errMsg}", logs };
        }

        WaitWindowClosed(dlg.Hwnd, timeoutMs: 3000);
        Thread.Sleep(350);

        // 3. 在激活的「联合体/结构体」编辑 Tab 的 _grid 中逐格剪贴板粘贴全部成员（完全免疫中文输入法）
        if (members is not null && members.Count > 0)
        {
            var grids = WalkFindAll(mainWin, e =>
                e.Current.AutomationId == "_grid" &&
                !Safe(() => e.Current.BoundingRectangle).IsEmpty &&
                Safe(() => e.Current.BoundingRectangle).Width > 200 &&
                Safe(() => e.Current.BoundingRectangle).Height > 100,
                maxDepth: 14);

            // 选取主编辑区内的 _grid（排除左侧工程树区域）
            var gridEl = grids.FirstOrDefault(g => Safe(() => g.Current.BoundingRectangle).Left > 220) ?? grids.FirstOrDefault();
            if (gridEl is null)
                return new { success = false, error = "创建成功但未找到成员表格 _grid，无法写入成员", logs };

            var gRect = Safe(() => gridEl.Current.BoundingRectangle);
            // 表头高约 20px，第 0 行第 0 列中心约 Top + 30px
            int row0X = (int)(gRect.Left + 65);
            int row0Y = (int)(gRect.Top + 30);
            ClickPoint(row0X, row0Y);
            Thread.Sleep(150);
            logs.Add($"已定位成员表 _grid ({row0X},{row0Y})，开始写入 {members.Count} 个成员");

            for (int mIdx = 0; mIdx < members.Count; mIdx++)
            {
                var mem = members[mIdx];
                // 第 0 列：成员名
                SetClipboardText(mem.Name.Trim());
                Thread.Sleep(40);
                SendKeys.SendWait("^v");
                Thread.Sleep(100);

                // 第 1 列：数据类型
                SendKeys.SendWait("{RIGHT}");
                Thread.Sleep(80);
                SetClipboardText(mem.DataType.Trim());
                Thread.Sleep(40);
                SendKeys.SendWait("^v");
                Thread.Sleep(120);

                // 可选第 2 列：注释 1
                if (!string.IsNullOrWhiteSpace(mem.Comment))
                {
                    SendKeys.SendWait("{RIGHT}");
                    Thread.Sleep(80);
                    SetClipboardText(mem.Comment.Trim());
                    Thread.Sleep(40);
                    SendKeys.SendWait("^v");
                    Thread.Sleep(100);
                    SendKeys.SendWait("{LEFT}");
                    Thread.Sleep(60);
                }

                // 若还有下一个成员，先换行并回到第 0 列
                if (mIdx < members.Count - 1)
                {
                    SendKeys.SendWait("{DOWN}");
                    Thread.Sleep(80);
                    SendKeys.SendWait("{LEFT}");
                    Thread.Sleep(80);
                }
                else
                {
                    // 提交最后一个单元格并收起可能的自动补全列表
                    SendKeys.SendWait("{ENTER}");
                    Thread.Sleep(120);
                    SendKeys.SendWait("{ESC}");
                    Thread.Sleep(100);
                }
            }
            logs.Add($"已完成 {members.Count} 个成员写入");
        }

        // 回读工程树确认新数据类型存在
        var createdNode = WalkFindFirst(dtRoot, e =>
            e.Current.ControlType == ControlType.TreeItem &&
            ExtractPureTreeItemName(e.Current.Name ?? "").Equals(typeName, StringComparison.OrdinalIgnoreCase),
            maxDepth: 3, maxNodes: 400);
        bool existsInTree = createdNode is not null;

        return new
        {
            success = existsInTree,
            kind = k,
            name = typeName,
            comment,
            memberCount = members?.Count ?? 0,
            treeNodeName = Safe(() => createdNode?.Current.Name),
            logs
        };
    });

    private void SetEditTextDirect(AutomationElement editEl, string value)
    {
        if (editEl.TryGetCurrentPattern(ValuePattern.Pattern, out var vpObj) && vpObj is ValuePattern vp)
        {
            try
            {
                vp.SetValue(value);
                return;
            }
            catch { }
        }
        var hwnd = new IntPtr(Safe(() => editEl.Current.NativeWindowHandle));
        if (hwnd != IntPtr.Zero)
        {
            SendMessage(hwnd, WM_SETTEXT, IntPtr.Zero, value);
            return;
        }
        ClickElementCenter(editEl);
        Thread.Sleep(80);
        SendKeys.SendWait("^a");
        Thread.Sleep(60);
        SetClipboardText(value);
        Thread.Sleep(40);
        SendKeys.SendWait("^v");
    }

    private static List<string> ReadScanModuleOrder(AutomationElement tree, List<string> logs)
    {
        var result = new List<string>();
        var progRoot = GetDirectChildren(tree).FirstOrDefault(n =>
            Safe(() => n.Current.ControlType) == ControlType.TreeItem &&
            (Safe(() => n.Current.Name) ?? "").Contains("程序", StringComparison.OrdinalIgnoreCase));
        if (progRoot is null)
        {
            logs.Add("工程树中未找到「程序」根节点");
            return result;
        }
        ExpandTreeItemIfCollapsed(progRoot);

        var scanFolder = GetDirectChildren(progRoot).FirstOrDefault(n =>
            Safe(() => n.Current.ControlType) == ControlType.TreeItem &&
            (Safe(() => n.Current.Name) ?? "").Contains("每次扫描执行型模块", StringComparison.OrdinalIgnoreCase));
        if (scanFolder is null)
        {
            logs.Add("「程序」下未找到「每次扫描执行型模块」节点");
            return result;
        }
        ExpandTreeItemIfCollapsed(scanFolder);

        foreach (var child in GetDirectChildren(scanFolder))
        {
            if (Safe(() => child.Current.ControlType) != ControlType.TreeItem) continue;
            var pure = ExtractPureTreeItemName(Safe(() => child.Current.Name) ?? "");
            if (!string.IsNullOrWhiteSpace(pure))
                result.Add(pure);
        }
        return result;
    }

    private static void ExpandTreeItemIfCollapsed(AutomationElement item)
    {
        if (item.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var epObj) && epObj is ExpandCollapsePattern ep)
        {
            if (Safe(() => ep.Current.ExpandCollapseState) == ExpandCollapseState.Collapsed)
            {
                Safe(() => ep.Expand());
                Thread.Sleep(150);
            }
        }
    }

    private static void DoubleClickPoint(int x, int y)
    {
        SetCursorPos(x, y);
        Thread.Sleep(40);
        mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(30);
        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(60);
        mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(30);
        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
    }

    private static void RightClickPoint(int x, int y)
    {
        SetCursorPos(x, y);
        Thread.Sleep(40);
        mouse_event(MOUSEEVENTF_RIGHTDOWN, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(30);
        mouse_event(MOUSEEVENTF_RIGHTUP, 0, 0, 0, UIntPtr.Zero);
    }

    private static string ExtractPureTreeItemName(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return "";
        var s = rawName.Trim();
        int colonIdx = s.IndexOf(':');
        if (colonIdx >= 0) s = s[..colonIdx].Trim();
        int bracketIdx = s.IndexOf(" [", StringComparison.Ordinal);
        if (bracketIdx >= 0) s = s[..bracketIdx].Trim();
        return s;
    }

    private static AutomationElement? FindProjectTreeItem(AutomationElement tree, string kind, string targetName)
    {
        var topNodes = GetDirectChildren(tree)
            .Where(c => Safe(() => c.Current.ControlType) == ControlType.TreeItem)
            .ToList();

        List<AutomationElement> searchRoots = kind switch
        {
            "program" => topNodes.Where(n => (Safe(() => n.Current.Name) ?? "").Contains("程序")).ToList(),
            "functionBlock" => topNodes.Where(n =>
            {
                var name = ExtractPureTreeItemName(Safe(() => n.Current.Name) ?? "");
                return name == "功能块" || name == "函数";
            }).ToList(),
            "struct" => topNodes.Where(n => ExtractPureTreeItemName(Safe(() => n.Current.Name) ?? "") == "数据类型").ToList(),
            "varGroup" => topNodes.Where(n => ExtractPureTreeItemName(Safe(() => n.Current.Name) ?? "") == "变量").ToList(),
            _ => new List<AutomationElement> { tree }
        };

        foreach (var root in searchRoots)
        {
            // 若分组节点未展开，先尝试展开
            if (root.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var epObj) && epObj is ExpandCollapsePattern ep)
            {
                if (Safe(() => ep.Current.ExpandCollapseState) == ExpandCollapseState.Collapsed)
                {
                    Safe(() => ep.Expand());
                    Thread.Sleep(150);
                }
            }

            var match = WalkFindFirst(root, e =>
            {
                if (e.Current.ControlType != ControlType.TreeItem) return false;
                var pure = ExtractPureTreeItemName(e.Current.Name ?? "");
                if (pure.Equals(targetName, StringComparison.OrdinalIgnoreCase)) return true;
                // 兼容 KV STUDIO Ver.13 将 "(Default)" 改名为 "(Default) 用户全局"
                if (kind == "varGroup" && targetName.Equals("(Default)", StringComparison.OrdinalIgnoreCase) &&
                    pure.StartsWith("(Default)", StringComparison.OrdinalIgnoreCase))
                    return true;
                return false;
            }, maxDepth: 4, maxNodes: 800);

            if (match is not null) return match;
        }

        return null;
    }

    private static bool FocusAndSelectTreeItem(AutomationElement tree, AutomationElement item)
    {
        if (item.TryGetCurrentPattern(ScrollItemPattern.Pattern, out var scObj) && scObj is ScrollItemPattern sc)
        {
            Safe(() => sc.ScrollIntoView());
            Thread.Sleep(100);
        }

        if (item.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selObj) && selObj is SelectionItemPattern sel)
        {
            Safe(() => sel.Select());
            Thread.Sleep(80);
        }

        var itemRect = Safe(() => item.Current.BoundingRectangle);
        var treeRect = Safe(() => tree.Current.BoundingRectangle);
        if (!itemRect.IsEmpty && itemRect.Width > 0 && itemRect.Height > 0)
        {
            int cx = (int)(itemRect.Left + Math.Min(45, Math.Max(15, itemRect.Width / 2)));
            int cy = (int)(itemRect.Top + itemRect.Height / 2);
            if (!treeRect.IsEmpty)
            {
                cx = (int)Math.Clamp(cx, treeRect.Left + 15, treeRect.Right - 24);
                cy = (int)Math.Clamp(cy, treeRect.Top + 6, treeRect.Bottom - 6);
            }
            ClickPoint(cx, cy);
            Thread.Sleep(100);
            return true;
        }

        return Safe(() => { item.SetFocus(); return true; });
    }

    private static (IntPtr Hwnd, string ClassName, string Title) WaitTopModalHwnd(
        int pid,
        IntPtr mainHwnd,
        IntPtr ignoreHwnd,
        int timeoutMs,
        Func<uint, string, string, bool>? filter = null)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var wins = EnumTopWindows((wPid, cls, title) =>
            {
                if (wPid != (uint)pid) return false;
                if (cls == "SysShadow" || cls == "CiceroUIWndFrame" || cls.Contains("IME", StringComparison.OrdinalIgnoreCase)) return false;
                if (string.IsNullOrEmpty(title)) return false;
                if (title == "变量编辑") return false;
                return filter is null || filter(wPid, cls, title);
            });
            var found = wins.FirstOrDefault(w => w.Hwnd != mainHwnd && w.Hwnd != ignoreHwnd);
            if (found.Hwnd != IntPtr.Zero) return found;
            Thread.Sleep(100);
        }
        return (IntPtr.Zero, "", "");
    }

    private static void WaitWindowClosed(IntPtr hwnd, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (!IsWindowVisible(hwnd)) return;
            Thread.Sleep(100);
        }
    }

    private static (IntPtr Hwnd, bool IsDocked, AutomationElement? ContainerEl, System.Windows.Rect GridRect, string? Error)
        OpenVarGroupEditor(int pid, AutomationElement mainWin, string groupName, List<string> logs)
    {
        var mainHwnd = new IntPtr(mainWin.Current.NativeWindowHandle);
        BringToForeground(mainWin);
        var tree = WalkFindFirst(mainWin, e => e.Current.AutomationId == "ProjectTreeView", maxDepth: 12);
        if (tree is null)
            return (IntPtr.Zero, false, null, System.Windows.Rect.Empty, "未找到 ProjectTreeView");

        var node = FindProjectTreeItem(tree, "varGroup", groupName);
        if (node is null)
            return (IntPtr.Zero, false, null, System.Windows.Rect.Empty, $"左侧「变量」下未找到变量组 '{groupName}'");

        if (node.TryGetCurrentPattern(ScrollItemPattern.Pattern, out var scObj) && scObj is ScrollItemPattern sc)
        {
            Safe(() => sc.ScrollIntoView());
            Thread.Sleep(100);
        }

        var rect = Safe(() => node.Current.BoundingRectangle);
        var treeRect = Safe(() => tree.Current.BoundingRectangle);
        if (rect.IsEmpty)
            return (IntPtr.Zero, false, null, System.Windows.Rect.Empty, $"无法获取变量组 '{groupName}' 屏幕坐标");

        int cx = (int)(rect.Left + Math.Min(35, Math.Max(12, rect.Width / 2)));
        int cy = (int)(rect.Top + rect.Height / 2);
        if (!treeRect.IsEmpty)
            cx = (int)Math.Clamp(cx, treeRect.Left + 15, treeRect.Right - 24);

        // 双击打开该变量组的「变量编辑」视图（Ver.12G 默认独立浮窗，Ver.13G 默认内嵌停靠 Tab 页）
        SetCursorPos(cx, cy);
        Thread.Sleep(50);
        mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(30);
        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(60);
        mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(30);
        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
        logs.Add($"已双击变量组 '{groupName}' ({cx},{cy})");

        var sw = Stopwatch.StartNew();
        IntPtr hostHwnd = IntPtr.Zero;
        bool isDocked = false;
        AutomationElement? containerEl = null;

        while (sw.ElapsedMilliseconds < 3500)
        {
            // 优先检查独立浮窗 (Ver.12G 默认)
            var found = EnumTopWindows((wPid, _, title) => wPid == (uint)pid && title == "变量编辑").FirstOrDefault();
            if (found.Hwnd != IntPtr.Zero)
            {
                hostHwnd = found.Hwnd;
                isDocked = false;
                containerEl = Safe(() => AutomationElement.FromHandle(found.Hwnd));
                if (containerEl is not null) break;
            }

            // 兼容停靠在主窗体内的「变量编辑」Tab 页 (Ver.13G 默认)
            var dockedCtrl = WalkFindFirst(mainWin, e => e.Current.AutomationId == "_kvVariableGlobalControl", maxDepth: 12);
            if (dockedCtrl is not null)
            {
                var dr = Safe(() => dockedCtrl.Current.BoundingRectangle);
                if (!dr.IsEmpty && dr.Width > 50 && dr.Height > 50)
                {
                    hostHwnd = mainHwnd;
                    isDocked = true;
                    containerEl = dockedCtrl;
                    break;
                }
            }

            Thread.Sleep(150);
        }

        if (hostHwnd == IntPtr.Zero || containerEl is null)
            return (IntPtr.Zero, false, null, System.Windows.Rect.Empty, "双击后未检测到「变量编辑」浮窗或停靠页");

        Thread.Sleep(200);

        // 核验当前视图过滤的组名是否正是目标组（兼容 Ver.13 "(Default) 用户全局" 与 "(Default)" 等价）
        var lbl = WalkFindFirst(containerEl, e => e.Current.AutomationId == "_labelFilteredGroupName", maxDepth: 8);
        var activeGroup = (Safe(() => lbl?.Current.Name) ?? "").Trim();
        bool groupMatches = string.IsNullOrEmpty(activeGroup)
            || activeGroup.Equals(groupName, StringComparison.OrdinalIgnoreCase)
            || (groupName.Equals("(Default)", StringComparison.OrdinalIgnoreCase) && activeGroup.StartsWith("(Default)", StringComparison.OrdinalIgnoreCase))
            || (activeGroup.Equals("(Default)", StringComparison.OrdinalIgnoreCase) && groupName.StartsWith("(Default)", StringComparison.OrdinalIgnoreCase));
        if (!groupMatches)
        {
            logs.Add($"[警告] 当前变量编辑视图显示组='{activeGroup}' 与目标组='{groupName}' 不一致");
            return (IntPtr.Zero, isDocked, null, System.Windows.Rect.Empty, $"变量编辑视图当前组为 '{activeGroup}'，未切换到 '{groupName}'");
        }

        var grid = WalkFindFirst(containerEl, e => e.Current.AutomationId == "_grid", maxDepth: 10);
        if (grid is null)
            return (IntPtr.Zero, isDocked, null, System.Windows.Rect.Empty, "「变量编辑」视图中未找到 _grid 表格控件");

        var gRect = Safe(() => grid.Current.BoundingRectangle);
        logs.Add($"已打开「变量编辑」视图 (isDocked={isDocked}, 组='{activeGroup}', _grid={(int)gRect.Left},{(int)gRect.Top},{(int)gRect.Width}x{(int)gRect.Height})");
        return (hostHwnd, isDocked, containerEl, gRect, null);
    }

    private static bool CloseVarEditorForm(int pid, List<string> logs)
    {
        var found = EnumTopWindows((wPid, _, title) => wPid == (uint)pid && title == "变量编辑").FirstOrDefault();
        if (found.Hwnd == IntPtr.Zero) return false;
        PostMessage(found.Hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        WaitWindowClosed(found.Hwnd, timeoutMs: 2000);
        logs.Add("已关闭「变量编辑」浮窗");
        return true;
    }

    private static bool InvokeExportMnemonicMenu(int pid, AutomationElement mainWin, List<string> logs)
    {
        var menuBar = WalkFindFirst(mainWin, e => e.Current.ControlType == ControlType.MenuBar, maxDepth: 4);
        if (menuBar is null)
        {
            logs.Add("未找到 MenuBar");
            return false;
        }

        var fileMenu = GetDirectChildren(menuBar).FirstOrDefault(m =>
            Safe(() => m.Current.ControlType) == ControlType.MenuItem &&
            (Safe(() => m.Current.Name) ?? "").Contains("文件", StringComparison.OrdinalIgnoreCase));
        if (fileMenu is null)
        {
            logs.Add("未找到菜单项 '文件'");
            return false;
        }

        ExpandOrInvoke(fileMenu);
        Thread.Sleep(350);

        var mnmItem = FindPopupMenuItem(pid, mainWin, fileMenu, "助记符", exactPrefer: false);
        if (mnmItem is null)
        {
            ClickElementCenter(fileMenu);
            Thread.Sleep(350);
            mnmItem = FindPopupMenuItem(pid, mainWin, fileMenu, "助记符", exactPrefer: false);
        }

        if (mnmItem is null)
        {
            var visible = ListVisiblePopupMenuItems(pid, mainWin, fileMenu);
            logs.Add($"展开文件菜单后未找到 '助记符列表'，可见菜单项=[{string.Join(", ", visible.Take(25))}]");
            SendKeys.SendWait("{ESC}");
            return false;
        }
        logs.Add($"找到菜单项: '{Safe(() => mnmItem.Current.Name)}'");

        ExpandOrInvoke(mnmItem);
        Thread.Sleep(350);

        var saveItem = FindPopupMenuItem(pid, mainWin, mnmItem, "保存", exactPrefer: true);
        if (saveItem is null)
        {
            HoverElementCenter(mnmItem);
            Thread.Sleep(400);
            saveItem = FindPopupMenuItem(pid, mainWin, mnmItem, "保存", exactPrefer: true);
        }
        if (saveItem is null)
        {
            SendKeys.SendWait("{RIGHT}");
            Thread.Sleep(350);
            saveItem = FindPopupMenuItem(pid, mainWin, mnmItem, "保存", exactPrefer: true);
        }

        if (saveItem is null)
        {
            var visible = ListVisiblePopupMenuItems(pid, mainWin, mnmItem);
            logs.Add($"未找到子菜单 '保存'，可见菜单项=[{string.Join(", ", visible.Take(25))}]");
            SendKeys.SendWait("{ESC}{ESC}");
            return false;
        }

        logs.Add($"触发子菜单: '{Safe(() => saveItem.Current.Name)}'");
        ClickElementCenter(saveItem);
        Thread.Sleep(450);
        return true;
    }

    public object InspectOpenDialogs() => RunOnMta(() =>
    {
        var (proc, mainWin) = FindKvsMainWindow();
        var list = new List<object>();
        foreach (var w in GetDesktopWindowsForPid(proc.Id))
        {
            var isMain = w.Current.NativeWindowHandle == mainWin.Current.NativeWindowHandle;
            list.Add(new
            {
                isMain,
                hwnd = $"0x{w.Current.NativeWindowHandle:X}",
                name = Safe(() => w.Current.Name),
                className = Safe(() => w.Current.ClassName),
                texts = isMain ? Array.Empty<string>() : CollectAllTexts(w).ToArray(),
                buttons = isMain ? Array.Empty<string>() : FindButtons(w).Select(b => Safe(() => b.Current.Name) ?? "").ToArray()
            });
        }

        foreach (var w in GetDirectChildren(mainWin).Where(c => Safe(() => c.Current.ControlType) == ControlType.Window))
        {
            list.Add(new
            {
                isMain = false,
                owned = true,
                hwnd = $"0x{w.Current.NativeWindowHandle:X}",
                name = Safe(() => w.Current.Name),
                className = Safe(() => w.Current.ClassName),
                texts = CollectAllTexts(w).ToArray(),
                buttons = FindButtons(w).Select(b => Safe(() => b.Current.Name) ?? "").ToArray()
            });
        }

        return new { success = true, pid = proc.Id, windows = list };
    });

    public object ProbeDialogByImport(string xmlFilePath) => RunOnMta(() =>
    {
        var fullPath = Path.GetFullPath(xmlFilePath);
        var (proc, mainWin) = FindKvsMainWindow();
        var mainHwnd = new IntPtr(mainWin.Current.NativeWindowHandle);
        BringToForeground(mainWin);

        var logs = new List<string>();
        if (!InvokeImportIecXmlMenu(proc.Id, mainWin, logs))
            return (object)new { success = false, error = "无法打开导入菜单", logs };

        IntPtr openDlgHwnd = IntPtr.Zero;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 6000)
        {
            var match = EnumTopWindows((wPid, cls, title) =>
                wPid == (uint)proc.Id && (cls == "#32770" || title.Contains("打开") || title.Contains("导入")))
                .FirstOrDefault(x => x.Hwnd != mainHwnd);
            if (match.Hwnd != IntPtr.Zero) { openDlgHwnd = match.Hwnd; break; }
            Thread.Sleep(100);
        }
        if (openDlgHwnd == IntPtr.Zero)
            return new { success = false, error = "未检测到文件框", logs };

        FillWin32OpenFileDialogAndConfirm(openDlgHwnd, fullPath, logs);

        sw.Restart();
        while (sw.ElapsedMilliseconds < 10000)
        {
            Thread.Sleep(200);
            var modal = FindTopModalHwnd(proc.Id, mainHwnd, ignoreHwnd: openDlgHwnd);
            if (modal.Hwnd == IntPtr.Zero) continue;

            var el = Safe(() => AutomationElement.FromHandle(modal.Hwnd));
            var uiaLines = new List<string>();
            if (el is not null) DumpUiaTree(el, 0, 10, uiaLines);

            var win32Children = EnumChildControls(modal.Hwnd)
                .Select(c => $"hwnd=0x{c.Hwnd.ToInt64():X} cls='{c.ClassName}' id={c.CtrlId} txt='{c.Text}'")
                .ToList();

            // Close dialog cleanly with 中止(C) or 确定
            var (_, btns) = ReadWin32DialogInfo(modal.Hwnd);
            ClickWin32MatchingButton(btns, "中止", "取消", "确定", "OK");

            return new
            {
                success = true,
                title = modal.Title,
                className = modal.ClassName,
                hwnd = $"0x{modal.Hwnd.ToInt64():X}",
                uiaLines,
                win32Children
            };
        }

        return new { success = false, error = "未等到目标弹窗", logs };
    });

    private static void DumpUiaTree(AutomationElement el, int depth, int maxDepth, List<string> lines)
    {
        if (depth > maxDepth) return;
        var indent = new string(' ', depth * 2);
        var ct = Safe(() => el.Current.ControlType.ProgrammaticName.Replace("ControlType.", "")) ?? "?";
        var name = Safe(() => el.Current.Name) ?? "";
        var aid = Safe(() => el.Current.AutomationId) ?? "";
        var cls = Safe(() => el.Current.ClassName) ?? "";
        var en = Safe(() => el.Current.IsEnabled);
        var r = Safe(() => el.Current.BoundingRectangle);
        var rectStr = r.IsEmpty ? "empty" : $"{(int)r.X},{(int)r.Y},{(int)r.Width}x{(int)r.Height}";
        var pats = Safe(() => string.Join(",", el.GetSupportedPatterns().Select(p => p.ProgrammaticName.Replace("PatternIdentifiers.Pattern", "")))) ?? "";
        string val = "";
        if (Safe(() => el.TryGetCurrentPattern(ValuePattern.Pattern, out var vpObj) && vpObj is ValuePattern vp ? (val = vp.Current.Value ?? "") : "") is not null) { }
        lines.Add($"{indent}[{ct}] Name='{name}' AutoId='{aid}' Cls='{cls}' En={en} Val='{val}' Rect={rectStr} Pats=[{pats}]");
        foreach (var ch in GetDirectChildren(el))
            DumpUiaTree(ch, depth + 1, maxDepth, lines);
    }

    private static bool HandleResolveDuplicateDialog(
        IntPtr modalHwnd,
        List<(IntPtr Hwnd, string Text)> dlgButtons,
        List<string> logs)
    {
        SetForegroundWindow(modalHwnd);
        Thread.Sleep(200);

        var dlgEl = Safe(() => AutomationElement.FromHandle(modalHwnd));
        if (dlgEl is null)
        {
            logs.Add("无法获取「解决重复」弹窗的 UIA 元素");
            return false;
        }

        int actedCount = 0;

        // 0. 定位「延续(N)」按钮（用于实时检测是否所有重复项均已解决）
        var continueBtn = WalkFindFirst(dlgEl, e =>
            e.Current.ControlType == ControlType.Button &&
            (e.Current.AutomationId == "_buttonOk" || (e.Current.Name ?? "").Contains("延续")),
            maxDepth: 6);

        // 1. 优先识别 KV STUDIO 的自绘网格 CommonConflictResolutionForm -> Pane(AutoId="_grid")
        var gridPane = WalkFindFirst(dlgEl, e =>
            e.Current.AutomationId == "_grid" && e.Current.ControlType == ControlType.Pane,
            maxDepth: 6);

        if (gridPane is not null)
        {
            var gRect = Safe(() => gridPane.Current.BoundingRectangle);
            if (!gRect.IsEmpty && gRect.Width > 100 && gRect.Height > 40)
            {
                // 列布局：结构体/程序名(~23%) | 覆盖(~27.2%中心) | 排除(~35%) | 类型 | 详细
                // 表头高约 20px，第 0 行中心约 Top + 30px，行高约 20px
                int colX = (int)(gRect.Left + gRect.Width * 0.272);
                int firstRowY = (int)(gRect.Top + 30);

                // 点击第 0 行「覆盖」复选框：同时勾选第 0 行并将网格焦点锁定在「覆盖」列
                ClickPoint(colX, firstRowY);
                actedCount++;
                Thread.Sleep(120);
                logs.Add($"已点击 _grid 第0行覆盖复选框 ({colX},{firstRowY})");

                // 若仍有多行重复，严格使用键盘 {DOWN} + {SPACE} 逐行勾选（每行仅勾 1 次，支持任意行数与自动滚动），
                // 切勿中途混用坐标步进点击，以免把已勾选的行反手取消勾选导致死循环；
                // 每勾一行实时检测「延续(N)」是否解锁，解锁即立刻停止。
                if (continueBtn is not null && !Safe(() => continueBtn.Current.IsEnabled))
                {
                    int maxRows = 120;
                    for (int row = 1; row < maxRows; row++)
                    {
                        SendKeys.SendWait("{DOWN}");
                        Thread.Sleep(45);
                        SendKeys.SendWait(" ");
                        Thread.Sleep(60);
                        actedCount++;

                        if (Safe(() => continueBtn.Current.IsEnabled))
                        {
                            logs.Add($"已通过键盘逐行勾选覆盖完成，共处理 {actedCount} 行，「延续(N)」已解锁");
                            break;
                        }
                    }
                }
            }
        }

        // 2. 通用兜底：若有“全部覆盖”按钮或标准 UIA 单元格/复选框
        if (actedCount == 0)
        {
            var selectAll = WalkFindFirst(dlgEl, e =>
            {
                var n = Safe(() => e.Current.Name) ?? "";
                var ct = Safe(() => e.Current.ControlType);
                return n.Contains("全部覆盖") && (ct == ControlType.Button || ct == ControlType.CheckBox);
            }, maxDepth: 8);

            if (selectAll is not null)
            {
                ClickOrToggleElement(selectAll);
                actedCount++;
                logs.Add($"已在「解决重复」点击全部覆盖控件: '{Safe(() => selectAll.Current.Name)}'");
            }
            else
            {
                var overwriteCells = WalkFindAll(dlgEl, e =>
                {
                    var ct = Safe(() => e.Current.ControlType);
                    if (ct == ControlType.Header || ct == ControlType.HeaderItem || ct == ControlType.Text || ct == ControlType.Window || ct == ControlType.Pane)
                        return false;
                    var n = Safe(() => e.Current.Name) ?? "";
                    if (!n.Contains("覆盖")) return false;
                    var rect = Safe(() => e.Current.BoundingRectangle);
                    return !rect.IsEmpty && rect.Width > 0 && rect.Height > 0;
                }, maxDepth: 10);

                foreach (var cell in overwriteCells)
                {
                    if (EnsureCellChecked(cell))
                    {
                        actedCount++;
                        logs.Add($"已勾选覆盖项: '{Safe(() => cell.Current.Name)}'");
                    }
                }
            }
        }

        // 3. 等待「延续(N)」按钮变为可用并点击
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 2000)
        {
            continueBtn ??= WalkFindFirst(dlgEl, e =>
                e.Current.ControlType == ControlType.Button &&
                (e.Current.AutomationId == "_buttonOk" || (e.Current.Name ?? "").Contains("延续")),
                maxDepth: 6);
            if (continueBtn is not null && Safe(() => continueBtn.Current.IsEnabled))
                break;
            Thread.Sleep(150);
        }

        if (continueBtn is not null && Safe(() => continueBtn.Current.IsEnabled))
        {
            if (!ClickWin32MatchingButton(dlgButtons, "延续"))
                ClickElementCenter(continueBtn);
            logs.Add($"已点击「解决重复」按钮: '{Safe(() => continueBtn.Current.Name)}' (已处理 {actedCount} 项)");
            return true;
        }

        // 若未成功解锁延续按钮，dump 完整控件树便于精确定位
        var dump = new List<string>();
        DumpUiaTree(dlgEl, 0, 8, dump);
        logs.Add($"「解决重复」处理后「延续(N)」仍不可用 (actedCount={actedCount})，控件树如下:");
        logs.AddRange(dump.Take(80));
        return false;
    }

    private static bool EnsureCellChecked(AutomationElement cell)
    {
        if (cell.TryGetCurrentPattern(TogglePattern.Pattern, out var tpObj) && tpObj is TogglePattern tp)
        {
            if (tp.Current.ToggleState != ToggleState.On)
            {
                Safe(() => tp.Toggle());
                Thread.Sleep(100);
            }
            return true;
        }

        if (cell.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var spObj) && spObj is SelectionItemPattern sp)
        {
            if (!sp.Current.IsSelected)
            {
                Safe(() => sp.Select());
                Thread.Sleep(100);
            }
            return true;
        }

        // WinForms DataGridViewCheckBoxCell：支持 ValuePattern("True"/"False")，首次点击可能仅聚焦
        bool hasValue = cell.TryGetCurrentPattern(ValuePattern.Pattern, out var vpObj) && vpObj is ValuePattern;
        var vp = hasValue ? (ValuePattern)vpObj : null;

        if (vp is not null && IsTruthyCellValue(Safe(() => vp.Current.Value)))
            return true;

        ClickElementCenter(cell);
        Thread.Sleep(140);

        if (vp is not null && !IsTruthyCellValue(Safe(() => vp.Current.Value)))
        {
            // 首次点击仅聚焦单元格，补点一次真正切换勾选状态
            ClickElementCenter(cell);
            Thread.Sleep(140);
        }

        return true;
    }

    private static bool IsTruthyCellValue(string? val)
    {
        if (string.IsNullOrWhiteSpace(val)) return false;
        return val.Equals("True", StringComparison.OrdinalIgnoreCase) ||
               val.Equals("Checked", StringComparison.OrdinalIgnoreCase) ||
               val == "1";
    }

    private static void ClickOrToggleElement(AutomationElement el)
    {
        if (el.TryGetCurrentPattern(TogglePattern.Pattern, out var tpObj) && tpObj is TogglePattern tp)
        {
            if (tp.Current.ToggleState != ToggleState.On)
                Safe(() => tp.Toggle());
            Thread.Sleep(120);
            return;
        }
        ClickElementCenter(el);
        Thread.Sleep(120);
    }

    private static void ClickPoint(int x, int y)
    {
        SetCursorPos(x, y);
        Thread.Sleep(40);
        mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(30);
        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
    }

    private static bool InvokeImportIecXmlMenu(int pid, AutomationElement mainWin, List<string> logs)
    {
        var menuBar = WalkFindFirst(mainWin, e => e.Current.ControlType == ControlType.MenuBar, maxDepth: 4);
        if (menuBar is null)
        {
            logs.Add("未找到 MenuBar");
            return false;
        }

        var fileMenu = GetDirectChildren(menuBar).FirstOrDefault(m =>
            Safe(() => m.Current.ControlType) == ControlType.MenuItem &&
            (Safe(() => m.Current.Name) ?? "").Contains("文件", StringComparison.OrdinalIgnoreCase));
        if (fileMenu is null)
        {
            logs.Add("未找到菜单项 '文件'");
            return false;
        }

        ExpandOrInvoke(fileMenu);
        Thread.Sleep(350);

        var importItem = FindPopupMenuItem(pid, mainWin, fileMenu, "导入", exactPrefer: false);
        if (importItem is null)
        {
            // Fallback: click fileMenu center via its UIA BoundingRectangle to open WinForms ToolStripDropDown
            ClickElementCenter(fileMenu);
            Thread.Sleep(350);
            importItem = FindPopupMenuItem(pid, mainWin, fileMenu, "导入", exactPrefer: false);
        }

        if (importItem is null)
        {
            var visible = ListVisiblePopupMenuItems(pid, mainWin, fileMenu);
            logs.Add($"展开文件菜单后未找到 '导入'，可见菜单项=[{string.Join(", ", visible.Take(25))}]");
            SendKeys.SendWait("{ESC}");
            return false;
        }
        logs.Add($"找到菜单项: '{Safe(() => importItem.Current.Name)}'");

        // Open "导入" submenu: try Expand, else hover its bounding rect + Right arrow
        ExpandOrInvoke(importItem);
        Thread.Sleep(350);

        var iecItem = FindPopupMenuItem(pid, mainWin, importItem, "61131-10", exactPrefer: false);
        if (iecItem is null)
        {
            HoverElementCenter(importItem);
            Thread.Sleep(400);
            iecItem = FindPopupMenuItem(pid, mainWin, importItem, "61131-10", exactPrefer: false);
        }
        if (iecItem is null)
        {
            SendKeys.SendWait("{RIGHT}");
            Thread.Sleep(350);
            iecItem = FindPopupMenuItem(pid, mainWin, importItem, "61131-10", exactPrefer: false);
        }

        if (iecItem is null)
        {
            var visible = ListVisiblePopupMenuItems(pid, mainWin, importItem);
            logs.Add($"未找到子菜单 'IEC 61131-10 XML 导入'，可见菜单项=[{string.Join(", ", visible.Take(25))}]");
            SendKeys.SendWait("{ESC}{ESC}");
            return false;
        }

        logs.Add($"触发子菜单: '{Safe(() => iecItem.Current.Name)}'");
        TraceLog($"Clicking menu item '{Safe(() => iecItem.Current.Name)}' via its UIA bounding rect (avoids COM modal deadlock)...");
        // Click the exact UIA BoundingRectangle center of the MenuItem so WinForms receives an async mouse click
        // rather than holding an open UIA InvokePattern COM call during OpenFileDialog.ShowDialog().
        ClickElementCenter(iecItem);
        Thread.Sleep(450);
        return true;
    }

    private static bool FillWin32OpenFileDialogAndConfirm(IntPtr openDlgHwnd, string fullPath, List<string> logs)
    {
        var children = EnumChildControls(openDlgHwnd);

        // Locate the Edit control for File Name (ControlId 1148 directly, or Edit inside ComboBoxEx32/ComboBox with ID 1148)
        IntPtr editHwnd = children
            .FirstOrDefault(c => c.ClassName.Equals("Edit", StringComparison.OrdinalIgnoreCase) && c.CtrlId == CMB_FILENAME_ID).Hwnd;

        if (editHwnd == IntPtr.Zero)
        {
            var combo = children.FirstOrDefault(c =>
                (c.ClassName.Equals("ComboBoxEx32", StringComparison.OrdinalIgnoreCase) ||
                 c.ClassName.Equals("ComboBox", StringComparison.OrdinalIgnoreCase)) &&
                c.CtrlId == CMB_FILENAME_ID);
            if (combo.Hwnd != IntPtr.Zero)
            {
                editHwnd = EnumChildControls(combo.Hwnd)
                    .FirstOrDefault(c => c.ClassName.Equals("Edit", StringComparison.OrdinalIgnoreCase)).Hwnd;
            }
        }

        if (editHwnd == IntPtr.Zero)
        {
            editHwnd = children.LastOrDefault(c => c.ClassName.Equals("Edit", StringComparison.OrdinalIgnoreCase)).Hwnd;
        }

        if (editHwnd == IntPtr.Zero)
        {
            logs.Add($"未找到文件名 Edit 控件 (子控件数={children.Count})");
            return false;
        }

        SetForegroundWindow(openDlgHwnd);
        Thread.Sleep(100);
        SendMessage(editHwnd, WM_SETTEXT, IntPtr.Zero, fullPath);
        logs.Add($"已通过 Win32 WM_SETTEXT 写入路径到 Edit(0x{editHwnd.ToInt64():X}): {fullPath}");
        Thread.Sleep(150);

        var openBtn = children.FirstOrDefault(c =>
            c.ClassName.Contains("Button", StringComparison.OrdinalIgnoreCase) && c.CtrlId == IDOK);
        if (openBtn.Hwnd == IntPtr.Zero)
        {
            openBtn = children.FirstOrDefault(c =>
                c.ClassName.Contains("Button", StringComparison.OrdinalIgnoreCase) &&
                (c.Text.Contains("打开") || c.Text.Contains("Open") || c.Text.Contains("保存") || c.Text.Contains("Save")));
        }

        if (openBtn.Hwnd != IntPtr.Zero)
        {
            PostMessage(openBtn.Hwnd, BM_CLICK, IntPtr.Zero, IntPtr.Zero);
            logs.Add($"已通过 Win32 BM_CLICK 点击按钮: '{openBtn.Text}'");
        }
        else
        {
            SendKeys.SendWait("{ENTER}");
            logs.Add("未找到打开按钮，已发送 Enter");
        }

        return true;
    }

    private static List<(IntPtr Hwnd, string ClassName, string Text, int CtrlId)> EnumChildControls(IntPtr parent)
    {
        var list = new List<(IntPtr, string, string, int)>();
        EnumChildWindows(parent, (h, _) =>
        {
            var cls = new System.Text.StringBuilder(128);
            var txt = new System.Text.StringBuilder(512);
            GetClassName(h, cls, cls.Capacity);
            GetWindowText(h, txt, txt.Capacity);
            list.Add((h, cls.ToString(), txt.ToString(), GetDlgCtrlID(h)));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    private static (IntPtr Hwnd, string ClassName, string Title) FindTopModalHwnd(int pid, IntPtr mainHwnd, IntPtr ignoreHwnd)
    {
        var wins = EnumTopWindows((wPid, cls, title) =>
        {
            if (wPid != (uint)pid) return false;
            if (string.IsNullOrEmpty(title) && cls.Contains("WindowsForms10.Window")) return false;
            if (title == "变量编辑") return false;
            return true;
        });

        return wins.FirstOrDefault(w => w.Hwnd != mainHwnd && w.Hwnd != ignoreHwnd);
    }

    private static (List<string> Texts, List<(IntPtr Hwnd, string Text)> Buttons) ReadWin32DialogInfo(IntPtr dlgHwnd)
    {
        var children = EnumChildControls(dlgHwnd);
        var texts = children
            .Where(c => (c.ClassName.Contains("Static", StringComparison.OrdinalIgnoreCase) ||
                         c.ClassName.Contains("DirectUIHWND", StringComparison.OrdinalIgnoreCase)) &&
                        !string.IsNullOrWhiteSpace(c.Text))
            .Select(c => c.Text.Trim())
            .Distinct()
            .ToList();

        var buttons = children
            .Where(c => c.ClassName.Contains("Button", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(c.Text))
            .Select(c => (c.Hwnd, c.Text.Replace("&", "").Trim()))
            .ToList();

        // Fallback to UIA text extraction only if Win32 Static texts are empty (e.g., TaskDialog / WinForms custom label)
        if (texts.Count == 0)
        {
            var el = Safe(() => AutomationElement.FromHandle(dlgHwnd));
            if (el is not null)
                texts = CollectAllTexts(el);
        }

        return (texts, buttons);
    }

    private static bool ClickWin32MatchingButton(List<(IntPtr Hwnd, string Text)> buttons, params string[] keywords)
    {
        foreach (var k in keywords)
        {
            var match = buttons.FirstOrDefault(b => b.Text.Contains(k, StringComparison.OrdinalIgnoreCase));
            if (match.Hwnd != IntPtr.Zero)
            {
                PostMessage(match.Hwnd, BM_CLICK, IntPtr.Zero, IntPtr.Zero);
                return true;
            }
        }
        return false;
    }

    private static bool FillOpenFileDialogAndConfirm(AutomationElement openDlg, string fullPath, List<string> logs)
    {
        var edit = WalkFindFirst(openDlg,
            e => e.Current.ControlType == ControlType.Edit && e.Current.AutomationId == "1148",
            maxDepth: 8);

        if (edit is null)
        {
            var edits = WalkFindAll(openDlg, e => e.Current.ControlType == ControlType.Edit, maxDepth: 8);
            edit = edits.FirstOrDefault(e =>
            {
                var n = Safe(() => e.Current.Name) ?? "";
                return n.Contains("文件名") || n.Contains("File name");
            }) ?? edits.LastOrDefault();
        }

        if (edit is null)
        {
            logs.Add("未找到文件选择框中的文件名输入框");
            return false;
        }

        if (edit.TryGetCurrentPattern(ValuePattern.Pattern, out var vpObj) && vpObj is ValuePattern vp)
        {
            vp.SetValue(fullPath);
            logs.Add($"已通过 ValuePattern 写入路径: {fullPath}");
        }
        else
        {
            edit.SetFocus();
            Thread.Sleep(100);
            RunClipboardOnSta(() => { Clipboard.SetText(fullPath, TextDataFormat.UnicodeText); return true; });
            SendKeys.SendWait("^a");
            Thread.Sleep(40);
            SendKeys.SendWait("^v");
            logs.Add($"已通过剪贴板粘贴路径: {fullPath}");
        }

        Thread.Sleep(200);

        var openBtn = WalkFindFirst(openDlg,
            e => e.Current.ControlType == ControlType.Button && e.Current.AutomationId == "1",
            maxDepth: 6);

        if (openBtn is null)
        {
            var btns = FindButtons(openDlg);
            openBtn = btns.FirstOrDefault(b =>
            {
                var n = Safe(() => b.Current.Name) ?? "";
                return n.StartsWith("打开") || n.StartsWith("Open");
            });
        }

        if (openBtn is not null)
        {
            InvokeButtonNonBlocking(openBtn);
            logs.Add($"已点击按钮: '{Safe(() => openBtn.Current.Name)}'");
        }
        else
        {
            SendKeys.SendWait("{ENTER}");
            logs.Add("未定位到打开按钮，已发送 Enter");
        }

        return true;
    }

    private static (string Text, string Debug) CopyOutputTreeText(int pid, AutomationElement mainWin)
    {
        var outputTree = WalkFindFirst(mainWin, e => e.Current.AutomationId == "outputTreeControl1", maxDepth: 12);
        if (outputTree is null) return ("", "WalkFindFirst 未找到 outputTreeControl1");

        var firstItem = GetDirectChildren(outputTree)
            .FirstOrDefault(c => Safe(() => c.Current.ControlType) == ControlType.TreeItem);
        if (firstItem is not null && firstItem.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selObj) && selObj is SelectionItemPattern sel)
        {
            Safe(() => sel.Select());
            Thread.Sleep(150);
        }

        string sentinel = $"__KVS_MCP_SENTINEL_{Guid.NewGuid():N}__";
        RunClipboardOnSta(() => { Clipboard.SetText(sentinel, TextDataFormat.UnicodeText); return true; });

        var treeRect = outputTree.Current.BoundingRectangle;
        var targetRect = firstItem is not null && !firstItem.Current.BoundingRectangle.IsEmpty
            ? firstItem.Current.BoundingRectangle
            : treeRect;

        int cx = (int)(targetRect.Left + Math.Min(80, Math.Max(15, targetRect.Width / 2)));
        int cy = (int)(targetRect.Top + Math.Min(10, Math.Max(5, targetRect.Height / 2)));
        if (!treeRect.IsEmpty)
        {
            cx = (int)Math.Clamp(cx, treeRect.Left + 10, treeRect.Right - 10);
            cy = (int)Math.Clamp(cy, treeRect.Top + 10, treeRect.Bottom - 10);
        }

        SetCursorPos(cx, cy);
        Thread.Sleep(80);
        mouse_event(MOUSEEVENTF_RIGHTDOWN, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(40);
        mouse_event(MOUSEEVENTF_RIGHTUP, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(350);

        var copyItem = FindPopupMenuItem(pid, mainWin, outputTree, "复制", exactPrefer: true)
                       ?? FindPopupMenuItem(pid, mainWin, outputTree, "Copy", exactPrefer: false);

        if (copyItem is not null)
        {
            if (!TryInvokeMenuItem(copyItem))
                ClickElementCenter(copyItem);
            Thread.Sleep(300);
        }
        else
        {
            var visible = ListVisiblePopupMenuItems(pid, mainWin, outputTree);
            SendKeys.SendWait("{ESC}");
            return ("", $"右键后未找到'复制'菜单项，可见菜单项=[{string.Join(", ", visible)}]");
        }

        for (int i = 0; i < 12; i++)
        {
            var txt = RunClipboardOnSta(() => Clipboard.ContainsText() ? Clipboard.GetText() : "");
            if (!string.IsNullOrEmpty(txt) && txt != sentinel)
                return (txt, "ok");
            Thread.Sleep(100);
        }

        return ("", $"点击了'{Safe(() => copyItem.Current.Name)}'但剪贴板未更新");
    }

    private static List<string> ListVisiblePopupMenuItems(int pid, AutomationElement mainWin, AutomationElement? anchor)
    {
        var names = new List<string>();
        foreach (var root in GetPopupSearchRoots(pid, mainWin, anchor))
        {
            foreach (var item in WalkFindAll(root, e => e.Current.ControlType == ControlType.MenuItem, maxDepth: 6))
            {
                var n = Safe(() => item.Current.Name);
                var rect = Safe(() => item.Current.BoundingRectangle);
                if (!string.IsNullOrWhiteSpace(n) && !rect.IsEmpty && rect.Width > 0)
                    names.Add(n);
            }
        }
        return names.Distinct().ToList();
    }

    private static List<AutomationElement> GetPopupSearchRoots(int pid, AutomationElement mainWin, AutomationElement? anchor)
    {
        var roots = new List<AutomationElement>();
        if (anchor is not null) roots.Add(anchor);

        foreach (var w in GetDesktopWindowsForPid(pid))
        {
            if (w.Current.NativeWindowHandle == mainWin.Current.NativeWindowHandle) continue;
            roots.Add(w);
        }

        // Also check classic Win32 popup menus (#32768) via instant Win32 EnumWindows
        foreach (var (hwnd, _, _) in EnumTopWindows((_, cls, _) => cls == "#32768"))
        {
            var el = Safe(() => AutomationElement.FromHandle(hwnd));
            if (el is not null) roots.Add(el);
        }

        return roots;
    }

    private static AutomationElement? FindPopupMenuItem(int pid, AutomationElement mainWin, AutomationElement? anchor, string keyword, bool exactPrefer)
    {
        var candidates = new List<AutomationElement>();

        foreach (var root in GetPopupSearchRoots(pid, mainWin, anchor))
        {
            var items = WalkFindAll(root, e =>
            {
                if (e.Current.ControlType != ControlType.MenuItem) return false;
                var n = e.Current.Name ?? "";
                if (!n.Contains(keyword, StringComparison.OrdinalIgnoreCase)) return false;
                var r = e.Current.BoundingRectangle;
                return !r.IsEmpty && r.Width > 0 && r.Height > 0;
            }, maxDepth: 6);
            candidates.AddRange(items);
        }

        if (candidates.Count == 0) return null;

        if (exactPrefer)
        {
            var exact = candidates.FirstOrDefault(c =>
            {
                var n = (Safe(() => c.Current.Name) ?? "").Trim();
                return n == keyword || n.StartsWith(keyword + "(");
            });
            if (exact is not null) return exact;
        }

        return candidates[0];
    }

    private static AutomationElement? WaitForModalDialog(int pid, AutomationElement mainWin, int timeoutMs, Func<AutomationElement, bool> predicate)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var dlg = FindAnyModalDialog(pid, mainWin, predicate);
            if (dlg is not null) return dlg;
            Thread.Sleep(150);
        }
        return null;
    }

    private static AutomationElement? FindAnyModalDialog(int pid, AutomationElement mainWin, Func<AutomationElement, bool>? predicate = null)
    {
        foreach (var w in GetDirectChildren(mainWin))
        {
            if (Safe(() => w.Current.ControlType) != ControlType.Window) continue;
            var autoId = Safe(() => w.Current.AutomationId) ?? "";
            if (autoId == "KvVariableForm") continue;
            if (predicate is null || Safe(() => predicate(w))) return w;
        }

        foreach (var w in GetDesktopWindowsForPid(pid))
        {
            if (w.Current.NativeWindowHandle == mainWin.Current.NativeWindowHandle) continue;
            var name = Safe(() => w.Current.Name) ?? "";
            var cls = Safe(() => w.Current.ClassName) ?? "";
            if (string.IsNullOrEmpty(name) && cls.Contains("WindowsForms10.Window")) continue;
            if (predicate is null || Safe(() => predicate(w))) return w;
        }
        return null;
    }

    private static List<AutomationElement> FindButtons(AutomationElement dlg)
    {
        return WalkFindAll(dlg,
            e => e.Current.ControlType == ControlType.Button && !string.IsNullOrWhiteSpace(e.Current.Name),
            maxDepth: 8);
    }

    private static List<string> CollectAllTexts(AutomationElement dlg)
    {
        return WalkFindAll(dlg, e => e.Current.ControlType == ControlType.Text, maxDepth: 8)
            .Select(t => (Safe(() => t.Current.Name) ?? "").Trim())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();
    }

    private static string ReadPrimaryStatusText(AutomationElement mainWin)
    {
        var sb = WalkFindFirst(mainWin, e => e.Current.ControlType == ControlType.StatusBar, maxDepth: 4);
        if (sb is null) return "";
        var first = GetDirectChildren(sb).FirstOrDefault(c => Safe(() => c.Current.ControlType) == ControlType.Text);
        return Safe(() => first?.Current.Name) ?? "";
    }

    private static void TrySelectRadioOrCheck(AutomationElement dlg, params string[] keywords)
    {
        var radios = WalkFindAll(dlg, e => e.Current.ControlType == ControlType.RadioButton, maxDepth: 8);
        foreach (var r in radios)
        {
            var n = Safe(() => r.Current.Name) ?? "";
            if (keywords.Any(k => n.Contains(k, StringComparison.OrdinalIgnoreCase)))
            {
                if (r.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var sp) && sp is SelectionItemPattern sip)
                    sip.Select();
                return;
            }
        }
    }

    private static bool InvokeFirstMatchingButton(List<AutomationElement> buttons, params string[] keywords)
    {
        foreach (var k in keywords)
        {
            var match = buttons.FirstOrDefault(b => (Safe(() => b.Current.Name) ?? "").Contains(k, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                InvokeButton(match);
                return true;
            }
        }
        return false;
    }

    private static void HoverElementCenter(AutomationElement elem)
    {
        var r = Safe(() => elem.Current.BoundingRectangle);
        if (r.IsEmpty) return;
        SetCursorPos((int)(r.Left + r.Width / 2), (int)(r.Top + r.Height / 2));
    }

    private static void ClickElementCenter(AutomationElement elem)
    {
        var r = Safe(() => elem.Current.BoundingRectangle);
        if (r.IsEmpty) return;
        SetCursorPos((int)(r.Left + r.Width / 2), (int)(r.Top + r.Height / 2));
        Thread.Sleep(50);
        mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(30);
        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
    }

    private static void ExpandOrInvoke(AutomationElement elem)
    {
        if (elem.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var ep) && ep is ExpandCollapsePattern ecp)
        {
            var t = Task.Run(() => Safe(() => ecp.Expand()));
            t.Wait(400);
            return;
        }
        InvokeMenuItemNonBlocking(elem);
    }

    private static bool TryInvokeMenuItem(AutomationElement elem)
    {
        if (elem.TryGetCurrentPattern(InvokePattern.Pattern, out var ip) && ip is InvokePattern inv)
        {
            try { inv.Invoke(); return true; } catch { }
        }
        if (elem.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var ep) && ep is ExpandCollapsePattern ecp)
        {
            try { ecp.Expand(); return true; } catch { }
        }
        return false;
    }

    private static void InvokeMenuItemNonBlocking(AutomationElement elem)
    {
        if (elem.TryGetCurrentPattern(InvokePattern.Pattern, out var ip) && ip is InvokePattern inv)
        {
            var t = Task.Run(() => Safe(() => inv.Invoke()));
            t.Wait(250);
            return;
        }
        ClickElementCenter(elem);
    }

    private static void InvokeButtonNonBlocking(AutomationElement btn)
    {
        if (btn.TryGetCurrentPattern(InvokePattern.Pattern, out var ip) && ip is InvokePattern inv)
        {
            var t = Task.Run(() => Safe(() => inv.Invoke()));
            t.Wait(250);
            return;
        }
        ClickElementCenter(btn);
    }

    private static void InvokeButton(AutomationElement btn)
    {
        InvokeButtonNonBlocking(btn);
    }

    private static T? Safe<T>(Func<T> fn)
    {
        try { return fn(); } catch { return default; }
    }

    private static void Safe(Action fn)
    {
        try { fn(); } catch { }
    }
}
