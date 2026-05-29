using System.Diagnostics;
using System.Runtime.InteropServices;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA2;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace WindowsAutomationMCP;

// ---------------------------------------------------------------------------
// YAML model
// ---------------------------------------------------------------------------

public class AutomationScript
{
    public string Executable { get; set; } = "";
    public string? WorkingDirectory { get; set; }
    public string? MainWindow { get; set; }
    public List<WindowStep> Steps { get; set; } = new();
}

public class WindowStep
{
    public string WindowTitle { get; set; } = "";
    public List<StepAction> Actions { get; set; } = new();
}

public class StepAction
{
    public string Type { get; set; } = "";
    public string FieldName { get; set; } = "";
    public string? Value { get; set; }
}

// ---------------------------------------------------------------------------
// Runner
// ---------------------------------------------------------------------------

public class FlaUIYamlRunner
{
    private readonly Action<string> log;
    private readonly TimeSpan _findTimeout = TimeSpan.FromSeconds(10);
    private readonly TimeSpan _windowTimeout = TimeSpan.FromSeconds(10);
    private Application? _app;
    private UIA2Automation? _automation;
    private string? _mainWindowName;

    // Fresh-launch mode
    public FlaUIYamlRunner(Action<string> log) { this.log = log; }

    // Attach mode — reuse an existing app/automation from a prior launch_app or attach_app call
    public FlaUIYamlRunner(Action<string> log, Application app, UIA2Automation automation)
    {
        this.log = log;
        _app = app;
        _automation = automation;
    }

    public void RunScript(string yamlPath)
    {
        if (!File.Exists(yamlPath))
            throw new FileNotFoundException($"YAML script not found: {yamlPath}");

        var script = ParseYaml(yamlPath);
        ExecuteScript(script);
    }

    private AutomationScript ParseYaml(string yamlPath)
    {
        var yaml = File.ReadAllText(yamlPath);
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(PascalCaseNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();
        return deserializer.Deserialize<AutomationScript>(yaml);
    }

    private void ExecuteScript(AutomationScript script)
    {
        // Attach mode: app and automation were injected by the constructor — skip launch
        if (_app == null)
        {
            var workingDir = !string.IsNullOrWhiteSpace(script.WorkingDirectory)
                ? script.WorkingDirectory
                : Path.GetDirectoryName(script.Executable) ?? "";

            var psi = new ProcessStartInfo
            {
                FileName = script.Executable,
                WorkingDirectory = workingDir,
                UseShellExecute = true,
            };

            _app = Application.Launch(psi);
            _automation = new UIA2Automation();
        }

        try
        {
            var mainWindow = _app.GetMainWindow(_automation!, _windowTimeout)
                ?? throw new Exception("Main window did not appear within timeout.");

            _mainWindowName = mainWindow.Name;
            log($"[Main Window] '{mainWindow.Name}' found.");

            foreach (var step in script.Steps)
            {
                log($"[Step] Looking for: {step.WindowTitle}");

                AutomationElement window;
                if (step.WindowTitle.Equals("__MainWindow__", StringComparison.OrdinalIgnoreCase))
                {
                    window = mainWindow;
                    log("  [Info] Using main window.");
                }
                else
                {
                    window = FindWindow(_app, _automation!, step.WindowTitle, mainWindow);
                    if (window == null)
                    {
                        log($"  [WARN] Window '{step.WindowTitle}' not found — skipping.");
                        continue;
                    }
                }

                ExecuteActions(window, step.Actions);
            }
        }
        finally
        {
            // app.Close(); — leave open so caller can inspect results
        }
    }

    private AutomationElement FindWindow(Application app, UIA2Automation automation, string title, AutomationElement mainWindow)
    {
        var deadline = DateTime.UtcNow + _windowTimeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                foreach (var w in app.GetAllTopLevelWindows(automation))
                    if (TitleMatches(w.Name, title)) return w;
            }
            catch { }

            foreach (var child in mainWindow.FindAllDescendants())
                if (TitleMatches(child.Name, title)) return child;

            Thread.Sleep(500);
        }
        return null!;
    }

    private static bool TitleMatches(string? actual, string search)
    {
        if (string.IsNullOrEmpty(actual)) return false;
        actual = actual.TrimStart();
        search = search.Trim();
        return actual.Equals(search, StringComparison.OrdinalIgnoreCase)
            || actual.StartsWith(search + "\t", StringComparison.OrdinalIgnoreCase)
            || actual.StartsWith(search + " ", StringComparison.OrdinalIgnoreCase);
    }

    private void ExecuteActions(AutomationElement window, List<StepAction> actions)
    {
        foreach (var action in actions)
        {
            log($"  [{action.Type}] {action.FieldName}" + (action.Value != null ? $" = {action.Value}" : ""));

            // MenuItem navigates its own path — skip the pre-check and dialog detection
            // (menu popups are transient and would cause false positives or menu defocus)
            if (action.Type?.Trim().ToLowerInvariant() == "menuitem")
            {
                ClickMenuItem(window, action.FieldName);
                continue;
            }

            // TypeInFocused types directly into whichever element currently has keyboard focus.
            // Use after PressKey:Tab to enter text without element lookup — needed for popup
            // forms where Edit controls are named by their current value, not their label.
            if (action.Type?.Trim().ToLowerInvariant() == "typeinfocused")
            {
                Keyboard.Type(action.Value ?? "");
                Thread.Sleep(100);
                continue;
            }

            // PressKey sends a virtual key without targeting a UI element.
            // FieldName holds the key name or a modifier+key combo: Tab, Enter, Escape,
            // F2–F12, Ctrl+N, Alt+I, Shift+Tab, Ctrl+Shift+S, etc.
            if (action.Type?.Trim().ToLowerInvariant() == "presskey")
            {
                static VirtualKeyShort? ParseBaseKey(string name) => name.ToUpperInvariant() switch
                {
                    "TAB"    => VirtualKeyShort.TAB,
                    "ENTER"  => VirtualKeyShort.RETURN,
                    "ESCAPE" => VirtualKeyShort.ESCAPE,
                    "F1"  => VirtualKeyShort.F1,
                    "F2"  => VirtualKeyShort.F2,
                    "F3"  => VirtualKeyShort.F3,
                    "F4"  => VirtualKeyShort.F4,
                    "F5"  => VirtualKeyShort.F5,
                    "F6"  => VirtualKeyShort.F6,
                    "F7"  => VirtualKeyShort.F7,
                    "F8"  => VirtualKeyShort.F8,
                    "F9"  => VirtualKeyShort.F9,
                    "F10" => VirtualKeyShort.F10,
                    "F11" => VirtualKeyShort.F11,
                    "F12" => VirtualKeyShort.F12,
                    "LEFT"  => VirtualKeyShort.LEFT,
                    "RIGHT" => VirtualKeyShort.RIGHT,
                    "UP"    => VirtualKeyShort.UP,
                    "DOWN"  => VirtualKeyShort.DOWN,
                    "HOME"  => VirtualKeyShort.HOME,
                    "END"   => VirtualKeyShort.END,
                    "DELETE" => VirtualKeyShort.DELETE,
                    "BACK"   => VirtualKeyShort.BACK,
                    "SPACE"  => VirtualKeyShort.SPACE,
                    _ when name.Length == 1 && char.IsLetter(name[0]) => (VirtualKeyShort)char.ToUpper(name[0]),
                    _ => null
                };

                var parts = (action.FieldName ?? "").Split('+');
                var baseKey = ParseBaseKey(parts[^1].Trim());
                if (baseKey == null)
                {
                    log($"  [WARN] Unknown key '{action.FieldName}' for PressKey — skipping.");
                }
                else if (parts.Length == 1)
                {
                    Keyboard.Press(baseKey.Value);
                }
                else
                {
                    var keys = new List<VirtualKeyShort>();
                    foreach (var part in parts[..^1])
                    {
                        switch (part.Trim().ToUpperInvariant())
                        {
                            case "CTRL":  keys.Add(VirtualKeyShort.CONTROL); break;
                            case "ALT":   keys.Add(VirtualKeyShort.ALT);     break;
                            case "SHIFT": keys.Add(VirtualKeyShort.SHIFT);   break;
                        }
                    }
                    keys.Add(baseKey.Value);
                    Keyboard.TypeSimultaneously(keys.ToArray());
                }
                Thread.Sleep(150);
                continue;
            }

            var el = FindElement(window, action.FieldName);
            if (el == null) { log($"  [WARN] Element '{action.FieldName}' not found — skipping."); continue; }

            switch (action.Type?.Trim().ToLowerInvariant())
            {
                case "menuitem": break; // handled above
                case "entertext":
                    // Focus the element then type directly — skipping FlaUI's Enter() which
                    // sends Ctrl+A first. In WinEmployee, Ctrl+A is bound to "Select All
                    // Records" on the list, which steals focus before typing starts, causing
                    // the first several keystrokes to hit toolbar shortcuts instead of the field.
                    el.Focus();
                    Thread.Sleep(200);
                    Keyboard.Type(action.Value ?? "");
                    Thread.Sleep(100);
                    break;
                case "click":
                    var clickSnap = SnapshotWindowHandles();
                    var asBtn = el.AsButton();
                    if (asBtn != null)
                        asBtn.Click();
                    else
                        Mouse.Click(el.GetClickablePoint());
                    CheckForErrorDialog(window, clickSnap);
                    break;
                case "select":
                    var combo = el.AsComboBox();
                    if (combo != null) combo.Select(action.Value!);
                    else el.AsListBoxItem()?.Select();
                    break;
                case "check":     el.AsCheckBox()?.Click(); break;
                case "focus":     el.Focus(); break;
                default: log($"  [WARN] Unknown action type: '{action.Type}'"); break;
            }
        }
    }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")]
    private static extern int SendMessageText(IntPtr hWnd, uint msg, IntPtr wParam, string lParam);

    private static void SetClipboardText(string text)
    {
        var hGlobal = Marshal.StringToHGlobalUni(text);
        try
        {
            OpenClipboard(IntPtr.Zero);
            EmptyClipboard();
            SetClipboardData(13 /* CF_UNICODETEXT */, hGlobal);
            CloseClipboard();
            hGlobal = IntPtr.Zero; // clipboard owns the memory now
        }
        finally
        {
            if (hGlobal != IntPtr.Zero) Marshal.FreeHGlobal(hGlobal);
        }
    }

    private HashSet<IntPtr> SnapshotWindowHandles()
    {
        var handles = new HashSet<IntPtr>();
        EnumWindows((hWnd, _) => { if (IsWindowVisible(hWnd)) handles.Add(hWnd); return true; }, IntPtr.Zero);
        return handles;
    }

    private void CheckForErrorDialog(AutomationElement expectedWindow, HashSet<IntPtr> knownHandles)
    {
        if (_automation == null) return;

        var dialogButtons = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "OK", "Cancel", "Yes", "No" };
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);

        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(300);
            try
            {
                var current = new List<IntPtr>();
                EnumWindows((hWnd, _) => { if (IsWindowVisible(hWnd)) current.Add(hWnd); return true; }, IntPtr.Zero);

                foreach (var hwnd in current)
                {
                    if (knownHandles.Contains(hwnd)) continue;

                    AutomationElement? w = null;
                    string? title = null;
                    try { w = _automation.FromHandle(hwnd); title = w?.Name; } catch { continue; }
                    if (w == null) continue;

                    var descendants = new List<AutomationElement>();
                    try { descendants.AddRange(w.FindAllDescendants()); } catch { }

                    bool isDialog = descendants.Any(d =>
                    {
                        try { return d.ControlType == FlaUI.Core.Definitions.ControlType.Button
                                     && dialogButtons.Contains(d.Name ?? ""); }
                        catch { return false; }
                    });
                    if (!isDialog) continue;

                    var parts = new List<string>();
                    if (!string.IsNullOrWhiteSpace(title)) parts.Add(title);
                    foreach (var d in descendants)
                    {
                        try { if (!string.IsNullOrWhiteSpace(d.Name) && d.Name != title) parts.Add(d.Name); }
                        catch { }
                    }
                    var detail = string.Join(" | ", parts.Distinct().Take(20));
                    var msg = $"[ERROR DIALOG] {detail}";
                    log($"  {msg}");
                    throw new Exception(msg);
                }
            }
            catch (Exception ex) when (ex.Message.StartsWith("[ERROR DIALOG]")) { throw; }
            catch { }
        }
    }

    private AutomationElement? FindElement(AutomationElement parent, string name)
    {
        var deadline = DateTime.UtcNow + _findTimeout;
        while (DateTime.UtcNow < deadline)
        {
            var all = parent.FindAllDescendants();

            // Primary: find a directly-named interactive element.
            var interactive = all.FirstOrDefault(d =>
                d.Name == name &&
                d.ControlType != FlaUI.Core.Definitions.ControlType.Text &&
                d.ControlType != FlaUI.Core.Definitions.ControlType.Pane &&
                d.ControlType != FlaUI.Core.Definitions.ControlType.Group);
            if (interactive != null) return interactive;

            // Fallback: find a label (Text/Pane) named with the target, then return the
            // first Edit that follows it in the UIA tree. Needed for popup forms (Crew,
            // Variety) where Edit controls are named by current value, not by field label.
            int labelIdx = -1;
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i].Name == name &&
                    (all[i].ControlType == FlaUI.Core.Definitions.ControlType.Text ||
                     all[i].ControlType == FlaUI.Core.Definitions.ControlType.Pane))
                {
                    labelIdx = i;
                    break;
                }
            }
            if (labelIdx >= 0)
            {
                for (int i = labelIdx + 1; i < all.Length; i++)
                    if (all[i].ControlType == FlaUI.Core.Definitions.ControlType.Edit)
                        return all[i];
            }

            Thread.Sleep(200);
        }
        return null;
    }

    private void ClickMenuItem(AutomationElement window, string menuPath)
    {
        var parts = menuPath.Split('>');
        foreach (var part in parts)
        {
            var name = part.Trim();
            // Always search from the window root — WinForms renders menu dropdowns as
            // popup elements that are NOT descendants of the clicked menu item, so
            // narrowing the search to `current` after each click breaks submenu navigation.
            var item = window.FindFirstDescendant(cf => cf.ByName(name));
            if (item == null) { log($"  [WARN] Menu item '{name}' not found."); return; }
            item.AsMenuItem()?.Click();
            Thread.Sleep(300);
        }
    }
}
