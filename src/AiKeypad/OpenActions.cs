using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AiKeypad;

// All interaction is explicit and injectable. There is no send/keystroke capability here.
public interface IDesktopActions
{
    Task OpenLinkAsync(string link);
    Task CopyTextAsync(string text);
    Task<bool> FocusExistingAsync(TargetApp app);
    async Task<NimbalystFocus> FocusNimbalystAsync(string? projectFolder) =>
        await FocusExistingAsync(TargetApp.Nimbalyst).ConfigureAwait(false) ? NimbalystFocus.Application : NimbalystFocus.Unavailable;
}
public enum NimbalystFocus { Unavailable, Application, Project }

public sealed class DesktopActions : IDesktopActions
{
    private static Task<T> OnSta<T>(Func<T> work)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => { try { completion.SetResult(work()); } catch (Exception e) { completion.SetException(e); } }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); return completion.Task;
    }
    public Task OpenLinkAsync(string link) => Task.Run(() =>
    {
        if (!OpenLinks.IsAllowed(link)) throw new ArgumentException("不支持的链接", nameof(link));
        using var process = Process.Start(new ProcessStartInfo(link) { UseShellExecute = true });
    });
    public Task CopyTextAsync(string text) => OnSta(() => { System.Windows.Forms.Clipboard.SetText(text); return true; });
    public async Task<bool> FocusExistingAsync(TargetApp app) =>
        app == TargetApp.Nimbalyst && await FocusNimbalystAsync(null).ConfigureAwait(false) != NimbalystFocus.Unavailable;

    public Task<NimbalystFocus> FocusNimbalystAsync(string? projectFolder) => Task.Run(async () =>
    {
        var fallback = nint.Zero;
        var processIds = new HashSet<uint>();
        foreach (var process in AppProcesses(TargetApp.Nimbalyst))
        {
            if (process is null) continue;
            try
            {
                processIds.Add((uint)process.Id);
                if (fallback == 0) fallback = process.MainWindowHandle;
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        var windows = new List<(nint Handle, string Title)>();
        if (!string.IsNullOrEmpty(projectFolder) && processIds.Count > 0)
        {
            _ = EnumWindows((window, context) =>
            {
                if (!IsWindowVisible(window)) return true;
                _ = WindowsForeground.GetWindowThreadProcessId(window, out var id);
                if (!processIds.Contains(id)) return true;
                var title = new StringBuilder(512);
                if (GetWindowText(window, title, title.Capacity) > 0) windows.Add((window, title.ToString()));
                return true;
            }, 0);
        }
        var (window, project) = SelectNimbalystWindow(projectFolder, windows, fallback);
        if (window == 0) return NimbalystFocus.Unavailable;
        if (IsIconic(window)) _ = ShowWindowAsync(window, 9);
        var activated = SetForegroundWindow(window);
        if (!project) return activated ? NimbalystFocus.Application : NimbalystFocus.Unavailable;
        var deadline = Environment.TickCount64 + 400;
        while (Environment.TickCount64 < deadline)
        {
            if (WindowsForeground.GetForegroundWindow() == window && !IsIconic(window)) return NimbalystFocus.Project;
            if (!activated && !IsIconic(window)) break;
            await Task.Delay(15).ConfigureAwait(false);
        }
        return activated || WindowsForeground.GetForegroundWindow() == window
            ? NimbalystFocus.Application : NimbalystFocus.Unavailable;
    });

    internal static (nint Handle, bool Project) SelectNimbalystWindow(string? folder,
        IEnumerable<(nint Handle, string Title)> visible, nint fallback)
    {
        if (string.IsNullOrEmpty(folder)) return (fallback, false);
        var title = folder + " - Nimbalyst";
        var matches = visible.Where(w => w.Title == title).Take(2).ToArray();
        return matches.Length == 1 ? (matches[0].Handle, true) : (fallback, false);
    }

    internal static bool? AppRunning(TargetApp app)
    {
        if (AppCatalog.BuiltIn(app)?.ImageSuffix is null) return null;
        try
        {
            bool? running = false;
            foreach (var process in AppProcesses(app))
            {
                if (process is not null) return true;
                running = null;
            }
            return running;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        { return null; }
    }
    // Share the executable identity check with opening Nimbalyst. An unreadable candidate leaves liveness unknown.
    private static IEnumerable<Process?> AppProcesses(TargetApp app)
    {
        var name = Path.GetFileNameWithoutExtension(AppCatalog.BuiltIn(app)?.ImageSuffix);
        if (string.IsNullOrEmpty(name)) yield break;
        var processes = Process.GetProcessesByName(name);
        try
        {
            foreach (var process in processes)
                if (!WindowsProcessImage.TryGetPath((uint)process.Id, out var path)) yield return null;
                else if (TargetIdentity.FromPath(path) == app) yield return process;
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }
    private delegate bool EnumWindow(nint window, nint context);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindow callback, nint context);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint window, int command);
}
public static class OpenLinks
{
    public const string NimbalystProjects = "nimbalyst://action/open-project-manager";
    // A prefilled link longer than this is not opened; the text is copied instead.
    public const int MaxLinkLength = 8000;
    public static string? NewConversation(TargetApp app, string input, ProjectEntry? project = null)
    {
        if (input.Length > 4000 || (project is not null && project.App != app)) return null;
        var text = app == TargetApp.Claude && input.StartsWith('/') ? " " + input : input;
        var encoded = Uri.EscapeDataString(text);
        if (app == TargetApp.Claude)
            return "claude://code/new?q=" + encoded + (project?.Path is { Length: > 0 } root ? "&folder=" + Uri.EscapeDataString(root) : "");
        if (app != TargetApp.Codex) return null;
        var path = ProjectCatalog.NormalizePath(project?.Path);
        var usableRoot = path is not null && Directory.Exists(path) && !path.Contains(@"\.codex\.chatgpt-projects\", StringComparison.OrdinalIgnoreCase);
        return "codex://new?prompt=" + encoded + (usableRoot ? "&path=" + Uri.EscapeDataString(path!) : project is not null ? "&projectId=" + Uri.EscapeDataString(project.Id) : "");
    }
    public static bool IsAllowed(string link) => link == NimbalystProjects || PublicLinks.IsAllowed(link) ||
        (link.StartsWith("claude://code/new?q=", StringComparison.Ordinal) && !link.Any(char.IsControl)) ||
        (link.StartsWith("codex://new?prompt=", StringComparison.Ordinal) && !link.Any(char.IsControl)) ||
        (link.StartsWith("claude://code/continue?session=", StringComparison.Ordinal) && ConversationRules.Link(new(TargetApp.Claude, link[31..], "", ConversationStatus.Idle, default)) == link) ||
        (link.StartsWith("codex://threads/", StringComparison.Ordinal) && ConversationRules.Link(new(TargetApp.Codex, link[16..], "", ConversationStatus.Idle, default)) == link);
}
public sealed class OpenActionService(IDesktopActions desktop, ConversationService? conversations = null,
    Func<TargetApp, bool>? includesApp = null, Func<string, Task<string?>>? resolveNimbalystProject = null)
{
    public async Task<OpenResult> OpenConversationAsync(Conversation conversation)
    {
        if (includesApp?.Invoke(conversation.App) == false) return new(false, Loc.Get("open.unavailable"));
        try
        {
            if (conversation.App == TargetApp.Nimbalyst)
            {
                var path = ProjectCatalog.NormalizePath(conversation.ProjectId);
                if (path is null && conversation.ProjectId is { Length: > 0 } id && resolveNimbalystProject is not null)
                    path = ProjectCatalog.NormalizePath(await resolveNimbalystProject(id).ConfigureAwait(false));
                var focus = await desktop.FocusNimbalystAsync(path is null ? null : Path.GetFileName(path)).ConfigureAwait(false);
                if (focus == NimbalystFocus.Unavailable) return new(false, Loc.Get("open.noNimWindow"));
                conversations?.MarkOpened(conversation);
                return new(true, focus == NimbalystFocus.Project ? "" : Loc.Get("open.switchedNim"));
            }
            var link = ConversationRules.Link(conversation);
            if (link is null) return new(false, Loc.Get("open.badId"));
            await desktop.OpenLinkAsync(link).ConfigureAwait(false); conversations?.MarkOpened(conversation);
            return new(true, "");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or System.Runtime.InteropServices.ExternalException or IOException)
        { return new(false, Loc.Get("open.openFailed")); }
    }
    public async Task<OpenResult> OpenProjectAsync(TargetApp app, string input, ProjectEntry? project = null)
    {
        if (includesApp?.Invoke(app) == false) return new(false, Loc.Get("open.unavailable"));
        if (input.Length > 4000) return new(false, Loc.Get("open.tooLong"));
        if (project is not null && project.App != app) return new(false, Loc.Get("open.projectMismatch"));
        try
        {
            if (app == TargetApp.Nimbalyst)
            {
                if (input.Length > 0) await desktop.CopyTextAsync(input).ConfigureAwait(false);
                _ = await desktop.FocusExistingAsync(app).ConfigureAwait(false);
                await desktop.OpenLinkAsync(OpenLinks.NimbalystProjects).ConfigureAwait(false);
                return new(true, input.Length == 0 ? project is null ? Loc.Get("open.pickProjectNim") : Loc.Format("open.pickNamed", project.Name) : project is null ? Loc.Get("open.copiedPickProject") : Loc.Format("open.pickNamedCopied", project.Name));
            }
            var link = OpenLinks.NewConversation(app, input, project);
            if (link is null) return new(false, Loc.Get("open.noLink"));
            await desktop.OpenLinkAsync(link).ConfigureAwait(false);
            return new(true, app == TargetApp.Claude && project is { Path: null } ? Loc.Format("open.newDragInto", project.Name) : input.Length > 0 ? Loc.Get("open.newPrefilled") : Loc.Get("open.newOpened"));
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or System.Runtime.InteropServices.ExternalException or IOException)
        { return new(false, Loc.Get("open.newFailed")); }
    }
    // A ready-made prompt: a new chat with the text filled in, or, when the text is too long for a link or the app only takes
    // pasted text, the text on the clipboard. The user always presses Send.
    internal async Task<OpenResult> OpenPrefilledAsync(TargetApp app, string text, string appName)
    {
        if (app != TargetApp.Nimbalyst)
        {
            var link = OpenLinks.NewConversation(app, text);
            if (link is null || link.Length > OpenLinks.MaxLinkLength)
            {
                try { await desktop.CopyTextAsync(text).ConfigureAwait(false); }
                catch (Exception e) when (e is System.Runtime.InteropServices.ExternalException or InvalidOperationException) { return new(false, Loc.Get("open.newFailed")); }
                return new(false, Loc.Format("guide.copiedLong", appName));
            }
        }
        return await OpenProjectAsync(app, text).ConfigureAwait(false);
    }
    public async Task<OpenResult> CreateAndOpenProjectAsync(NewProjectPlan plan, string input, bool confirmed, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        if (includesApp?.Invoke(TargetApp.Nimbalyst) == false) return new(false, Loc.Get("open.unavailable"));
        var created = await NewProjectPlanner.CreateAsync(plan, input, confirmed, now, cancellationToken).ConfigureAwait(false);
        if (!created.Success) return created;
        try
        {
            await desktop.CopyTextAsync(plan.Folder).ConfigureAwait(false);
            _ = await desktop.FocusExistingAsync(TargetApp.Nimbalyst).ConfigureAwait(false);
            await desktop.OpenLinkAsync(OpenLinks.NimbalystProjects).ConfigureAwait(false);
            return new(true, Loc.Get("open.folderOpenedNim"));
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or System.Runtime.InteropServices.ExternalException or IOException)
        { return new(false, Loc.Get("open.folderCopyFailed")); }
    }
}
