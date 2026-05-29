using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.UIA2;
using ModelContextProtocol.Server;

namespace WindowsAutomationMCP;

[McpServerToolType]
public class AutomationTools(AutomationSessionManager sessions, StaRunner sta)
{
    private static readonly TimeSpan FindTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan WindowTimeout = TimeSpan.FromSeconds(15);

    // -------------------------------------------------------------------------
    // launch_app
    // -------------------------------------------------------------------------
    [McpServerTool]
    [Description("Launch a Windows application. Returns a sessionId and the main window title.")]
    public Task<string> launch_app(
        [Description("Full path to the executable")] string executable,
        [Description("Working directory (defaults to the executable's folder)")] string? working_directory = null)
    {
        return sta.RunAsync(() =>
        {
            var psi = new ProcessStartInfo
            {
                FileName = executable,
                WorkingDirectory = working_directory ?? Path.GetDirectoryName(executable) ?? "",
                UseShellExecute = true,
            };

            var app = Application.Launch(psi);
            var automation = new UIA2Automation();
            var mainWindow = app.GetMainWindow(automation, WindowTimeout)
                ?? throw new Exception("Main window did not appear within timeout.");

            var session = new AutomationSession(app, automation);
            sessions.Add(session);

            return JsonSerializer.Serialize(new
            {
                sessionId = session.Id,
                mainWindowTitle = mainWindow.Name
            });
        });
    }

    // -------------------------------------------------------------------------
    // attach_app
    // -------------------------------------------------------------------------
    [McpServerTool]
    [Description("Attach to an already-running application by process name (e.g. 'WinEmployee'). Returns a sessionId and main window title — same shape as launch_app. Use this when the app is already open to avoid launching a second instance.")]
    public Task<string> attach_app(
        [Description("Process name without extension (e.g. 'WinEmployee')")] string process_name)
    {
        return sta.RunAsync(() =>
        {
            var proc = Process.GetProcessesByName(process_name).FirstOrDefault()
                ?? throw new Exception($"No running process named '{process_name}' found.");

            var app = Application.Attach(proc);
            var automation = new UIA2Automation();
            var mainWindow = app.GetMainWindow(automation, WindowTimeout)
                ?? throw new Exception("Main window not available.");

            var session = new AutomationSession(app, automation);
            sessions.Add(session);

            return JsonSerializer.Serialize(new
            {
                sessionId = session.Id,
                mainWindowTitle = mainWindow.Name
            });
        });
    }

    // -------------------------------------------------------------------------
    // list_sessions
    // -------------------------------------------------------------------------
    [McpServerTool]
    [Description("List all active automation sessions.")]
    public string list_sessions()
    {
        var ids = sessions.Ids.ToList();
        return ids.Count == 0
            ? "No active sessions."
            : string.Join(", ", ids);
    }

    // -------------------------------------------------------------------------
    // list_windows
    // -------------------------------------------------------------------------
    [McpServerTool]
    [Description("List all top-level windows visible for a session. Use this after launch_app to discover window titles before interacting.")]
    public Task<string> list_windows(
        [Description("Session ID returned by launch_app")] string session_id)
    {
        return sta.RunAsync(() =>
        {
            var session = sessions.Get(session_id);
            var windows = session.App.GetAllTopLevelWindows(session.Automation);
            var names = windows.Select(w => w.Name ?? "(no title)").ToArray();
            return JsonSerializer.Serialize(names);
        });
    }

    // -------------------------------------------------------------------------
    // inspect_window
    // -------------------------------------------------------------------------
    [McpServerTool]
    [Description("Inspect a window and return all named UI elements with their control type and current value. Use this to discover what controls are available before interacting.")]
    public Task<string> inspect_window(
        [Description("Session ID returned by launch_app")] string session_id,
        [Description("Window title to inspect, or '__MainWindow__' for the main window")] string window_title)
    {
        return sta.RunAsync(() =>
        {
            var session = sessions.Get(session_id);
            var window = ResolveWindow(session, window_title);

            var elements = window.FindAllDescendants()
                .Where(e => !string.IsNullOrWhiteSpace(e.Name))
                .Select(e =>
                {
                    string? value = null;
                    try
                    {
                        if (e.ControlType == ControlType.Edit)
                            value = e.AsTextBox()?.Text;
                        else if (e.ControlType == ControlType.ComboBox)
                            value = e.AsComboBox()?.SelectedItem?.Text;
                        else if (e.ControlType == ControlType.CheckBox)
                            value = e.AsCheckBox()?.IsChecked?.ToString();
                        else if (e.ControlType == ControlType.Text)
                            value = e.Name;
                    }
                    catch { }

                    return new
                    {
                        name = e.Name,
                        type = e.ControlType.ToString(),
                        value
                    };
                })
                .ToArray();

            return JsonSerializer.Serialize(new
            {
                windowTitle = window.Name,
                elementCount = elements.Length,
                elements
            });
        });
    }

    // -------------------------------------------------------------------------
    // click
    // -------------------------------------------------------------------------
    [McpServerTool]
    [Description("Click a button or other clickable element by name.")]
    public Task<string> click(
        [Description("Session ID")] string session_id,
        [Description("Window title, or '__MainWindow__'")] string window_title,
        [Description("Name of the element to click")] string element_name)
    {
        return sta.RunAsync(() =>
        {
            var session = sessions.Get(session_id);
            var window = ResolveWindow(session, window_title);
            var el = FindElement(window, element_name);
            el.AsButton()?.Click();
            return $"Clicked '{element_name}'.";
        });
    }

    // -------------------------------------------------------------------------
    // enter_text
    // -------------------------------------------------------------------------
    [McpServerTool]
    [Description("Type text into a text field (Edit control) by name.")]
    public Task<string> enter_text(
        [Description("Session ID")] string session_id,
        [Description("Window title, or '__MainWindow__'")] string window_title,
        [Description("Name of the text field")] string element_name,
        [Description("Text to enter")] string value)
    {
        return sta.RunAsync(() =>
        {
            var session = sessions.Get(session_id);
            var window = ResolveWindow(session, window_title);
            var el = FindElement(window, element_name);
            el.AsTextBox()?.Enter(value);
            return $"Entered text into '{element_name}'.";
        });
    }

    // -------------------------------------------------------------------------
    // select
    // -------------------------------------------------------------------------
    [McpServerTool]
    [Description("Select an item from a combo box or list box by name.")]
    public Task<string> select(
        [Description("Session ID")] string session_id,
        [Description("Window title, or '__MainWindow__'")] string window_title,
        [Description("Name of the combo/list control")] string element_name,
        [Description("Value to select")] string value)
    {
        return sta.RunAsync(() =>
        {
            var session = sessions.Get(session_id);
            var window = ResolveWindow(session, window_title);
            var el = FindElement(window, element_name);
            var combo = el.AsComboBox();
            if (combo != null)
                combo.Select(value);
            else
                el.AsListBoxItem()?.Select();
            return $"Selected '{value}' in '{element_name}'.";
        });
    }

    // -------------------------------------------------------------------------
    // click_menu
    // -------------------------------------------------------------------------
    [McpServerTool]
    [Description("Navigate a menu path separated by ' > ' (e.g. 'File > Employee > New').")]
    public Task<string> click_menu(
        [Description("Session ID")] string session_id,
        [Description("Window title, or '__MainWindow__'")] string window_title,
        [Description("Menu path, e.g. 'File > New' or 'Edit > Preferences > General'")] string menu_path)
    {
        return sta.RunAsync(() =>
        {
            var session = sessions.Get(session_id);
            var window = ResolveWindow(session, window_title);

            var parts = menu_path.Split('>').Select(p => p.Trim()).ToArray();
            AutomationElement current = window;

            foreach (var part in parts)
            {
                var item = FindElementWithTimeout(current, part, TimeSpan.FromSeconds(5))
                    ?? throw new Exception($"Menu item '{part}' not found in path '{menu_path}'.");
                item.AsMenuItem()?.Click();
                current = item;
                Thread.Sleep(300);
            }

            return $"Navigated menu: {menu_path}";
        });
    }

    // -------------------------------------------------------------------------
    // list_menu_items
    // -------------------------------------------------------------------------
    [McpServerTool]
    [Description("Open a top-level menu (e.g. 'Setup') and return all visible child menu item names. Use this to discover what sub-items exist before navigating.")]
    public Task<string> list_menu_items(
        [Description("Session ID")] string session_id,
        [Description("Window title, or '__MainWindow__'")] string window_title,
        [Description("Name of the top-level menu item to open (e.g. 'Setup')")] string menu_name)
    {
        return sta.RunAsync(() =>
        {
            var session = sessions.Get(session_id);
            var window = ResolveWindow(session, window_title);

            var menuItem = FindElementWithTimeout(window, menu_name, TimeSpan.FromSeconds(5))
                ?? throw new Exception($"Menu item '{menu_name}' not found.");
            menuItem.AsMenuItem()?.Click();
            Thread.Sleep(600);

            // First try: look in the menuItem's own descendants (works when submenu is in-process)
            var items = menuItem.FindAllDescendants()
                .Where(e => e.ControlType == ControlType.MenuItem && !string.IsNullOrWhiteSpace(e.Name))
                .Select(e => e.Name!)
                .Distinct()
                .ToList();

            // Second try: look in all top-level app windows for popup (WinForms ToolStripDropDown)
            if (items.Count == 0)
            {
                foreach (var w in session.App.GetAllTopLevelWindows(session.Automation))
                {
                    try
                    {
                        items.AddRange(
                            w.FindAllDescendants()
                             .Where(e => e.ControlType == ControlType.MenuItem && !string.IsNullOrWhiteSpace(e.Name))
                             .Select(e => e.Name!));
                    }
                    catch { }
                }
                items = items.Distinct().ToList();
            }

            // Close the open menu
            FlaUI.Core.Input.Keyboard.Press(FlaUI.Core.WindowsAPI.VirtualKeyShort.ESCAPE);

            return JsonSerializer.Serialize(new { menu = menu_name, items = items.ToArray() });
        });
    }

    // -------------------------------------------------------------------------
    // get_text
    // -------------------------------------------------------------------------
    [McpServerTool]
    [Description("Read the current text value of an Edit or Label control.")]
    public Task<string> get_text(
        [Description("Session ID")] string session_id,
        [Description("Window title, or '__MainWindow__'")] string window_title,
        [Description("Name of the control to read")] string element_name)
    {
        return sta.RunAsync(() =>
        {
            var session = sessions.Get(session_id);
            var window = ResolveWindow(session, window_title);
            var el = FindElement(window, element_name);
            var text = el.AsTextBox()?.Text ?? el.Name ?? "";
            return text;
        });
    }

    // -------------------------------------------------------------------------
    // check_checkbox
    // -------------------------------------------------------------------------
    [McpServerTool]
    [Description("Set a checkbox to checked or unchecked.")]
    public Task<string> check_checkbox(
        [Description("Session ID")] string session_id,
        [Description("Window title, or '__MainWindow__'")] string window_title,
        [Description("Name of the checkbox")] string element_name,
        [Description("true to check, false to uncheck")] bool check)
    {
        return sta.RunAsync(() =>
        {
            var session = sessions.Get(session_id);
            var window = ResolveWindow(session, window_title);
            var el = FindElement(window, element_name);
            var cb = el.AsCheckBox() ?? throw new Exception($"'{element_name}' is not a checkbox.");
            if (cb.IsChecked != check)
                cb.Click();
            return $"Checkbox '{element_name}' set to {check}.";
        });
    }

    // -------------------------------------------------------------------------
    // run_yaml_script
    // -------------------------------------------------------------------------
    [McpServerTool]
    [Description("Run a pre-written YAML automation script file from disk. Pass session_id to reuse an already-attached/launched app (login window steps are skipped automatically if the app is already logged in). Omit session_id to launch a fresh instance from the path in the YAML.")]
    public Task<string> run_yaml_script(
        [Description("Full path to the .yaml script file")] string yaml_path,
        [Description("Optional session ID from launch_app or attach_app. If provided the app is reused and the Executable field in the YAML is ignored.")] string? session_id = null)
    {
        return sta.RunAsync(() =>
        {
            var log = new StringBuilder();
            FlaUIYamlRunner runner;

            if (session_id != null)
            {
                var session = sessions.Get(session_id);
                runner = new FlaUIYamlRunner(msg => log.AppendLine(msg), session.App, session.Automation);
            }
            else
            {
                runner = new FlaUIYamlRunner(msg => log.AppendLine(msg));
            }

            try
            {
                runner.RunScript(yaml_path);
                log.AppendLine("[PASS] Script completed successfully.");
            }
            catch (Exception ex)
            {
                log.AppendLine($"[FAIL] {ex.Message}");
            }
            return log.ToString();
        });
    }

    // -------------------------------------------------------------------------
    // close_app
    // -------------------------------------------------------------------------
    [McpServerTool]
    [Description("Close the application and clean up the session.")]
    public Task<string> close_app(
        [Description("Session ID to close")] string session_id)
    {
        return sta.RunAsync(() =>
        {
            var session = sessions.Get(session_id);
            try { session.App.Close(); } catch { }
            sessions.Remove(session_id);
            return $"Session '{session_id}' closed.";
        });
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private AutomationElement ResolveWindow(AutomationSession session, string windowTitle)
    {
        if (windowTitle.Equals("__MainWindow__", StringComparison.OrdinalIgnoreCase))
        {
            return session.App.GetMainWindow(session.Automation, WindowTimeout)
                ?? throw new Exception("Main window not available.");
        }

        var deadline = DateTime.UtcNow + WindowTimeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                foreach (var w in session.App.GetAllTopLevelWindows(session.Automation))
                    if (TitleMatches(w.Name, windowTitle)) return w;
            }
            catch { }

            var main = session.App.GetMainWindow(session.Automation, TimeSpan.FromSeconds(1));
            if (main != null)
            {
                foreach (var child in main.FindAllDescendants())
                    if (TitleMatches(child.Name, windowTitle)) return child;
            }

            Thread.Sleep(500);
        }

        throw new Exception($"Window '{windowTitle}' not found within timeout.");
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

    private static AutomationElement FindElement(AutomationElement parent, string name) =>
        FindElementWithTimeout(parent, name, FindTimeout)
            ?? throw new Exception($"Element '{name}' not found within timeout.");

    private static AutomationElement? FindElementWithTimeout(AutomationElement parent, string name, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var el = parent.FindFirstDescendant(cf => cf.ByName(name));
            if (el != null) return el;
            Thread.Sleep(200);
        }
        return null;
    }
}
