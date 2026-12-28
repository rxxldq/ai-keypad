using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;

namespace AiKeypad;

// Every address the program may open, in one place. DocsUrl and IssuesUrl point into the public repository; if one is ever
// empty, each line and button that would use it is left out and the prompt drops the matching line.
internal static class PublicLinks
{
    internal static readonly string DocsUrl = "https://github.com/rxxldq/ai-keypad#readme";
    internal static readonly string IssuesUrl = "https://github.com/rxxldq/ai-keypad/issues";
    internal const string Download = "https://github.com/rxxldq/ai-keypad/releases/latest";
    internal const string Developer = "https://github.com/rxxldq";
    internal const string Website = "https://rxxldq.club/";
    internal static readonly string Contact = "mailto:" + Loc.Table(false)["guide.about.email"];
    internal const string Node = "https://nodejs.org/";
    internal const string Nimbalyst = "https://nimbalyst.com/";
    internal const string Original = "https://github.com/gantrol/codex-micro-monitor";
    internal const string PolicyRepo = "manager-worker-policy";
    internal const string PolicyNimbalystRepo = "manager-worker-policy-nimbalyst";
    internal const string DeveloperName = "rxxldq", OriginalAuthorName = "gantrol";
    internal static string Policy => "https://github.com/rxxldq/" + PolicyRepo;
    internal static string RepoFor(TargetApp host) => host == TargetApp.Nimbalyst ? PolicyNimbalystRepo : PolicyRepo;
    // The fixed whitelist: an address is opened only if it equals one of these exactly.
    internal static IReadOnlyList<string> Whitelist(string docs, string issues) =>
        new[] { Download, Developer, Website, Contact, Node, Nimbalyst, Original, Policy, "https://github.com/rxxldq/" + PolicyNimbalystRepo, docs, issues }.Where(link => link.Length > 0).ToArray();
    internal static bool IsAllowed(string link) => Whitelist(DocsUrl, IssuesUrl).Contains(link, StringComparer.Ordinal);
}

// The two optional addresses a window needs; tests pass filled ones.
internal sealed record GuideLinks(string Docs, string Issues)
{
    internal static GuideLinks Public => new(PublicLinks.DocsUrl, PublicLinks.IssuesUrl);
}

internal enum AppReadiness { Checking, Ready, NeedsLogin, CannotRead, Recognized }
internal enum UsageState { None, Working, Waiting, Off, Api }
internal sealed record GuideApp(AppDefinition App, AppReadiness State, bool Chats, bool Keys, UsageState Usage);

// What the tutorial says about this computer: only facts that were detected.
internal sealed record GuideFacts(ImmutableArray<GuideApp> Apps)
{
    internal UsageState ClaudeUsage => Apps.FirstOrDefault(a => a.App.Id == TargetApp.Claude)?.Usage ?? UsageState.None;

    internal static GuideFacts Build(IReadOnlyList<AppDefinition> installed, ConversationSnapshot conversations,
        QuotaSnapshot quotas, bool conversationsLoaded, bool claudeStatusline) =>
        new(installed.Select(app =>
        {
            var chats = conversations.Recent.Concat(conversations.Visible).Any(c => c.App == app.Id);
            var keys = Enum.GetValues<KeyAction>().Any(app.Supports);
            var account = quotas.Accounts.FirstOrDefault(a => a.App == app.Id);
            var usage = !app.Has(AppCapability.Quota) ? UsageState.None
                : account?.IsApi == true ? UsageState.Api
                : account is { } a && (a.FiveHourRemaining is not null || a.WeeklyRemaining is not null) ? UsageState.Working
                : app.Id == TargetApp.Claude && !claudeStatusline ? UsageState.Off : UsageState.Waiting;
            var state = !app.Has(AppCapability.Conversations) ? keys ? AppReadiness.Ready : AppReadiness.Recognized
                : !conversationsLoaded ? AppReadiness.Checking
                : conversations.MissingSources.Contains(app.Id) ? AppReadiness.NeedsLogin
                : conversations.Unavailable.Contains(app.Id) || conversations.FailedReads.Contains(app.Id) ? AppReadiness.CannotRead
                : chats ? AppReadiness.Ready : AppReadiness.NeedsLogin;
            return new GuideApp(app, state, chats, keys, usage);
        }).ToImmutableArray());
}

// Four pages in a fixed order; Division is an optional page that is not part of the flow, Prompt and About are reached from buttons.
internal enum GuidePage { Apps, Place, HowTo, Tips, DivisionIntro, Division, Prompt, About, Settings }

internal static class GuideFlow
{
    internal static readonly ImmutableArray<GuidePage> Main = [GuidePage.Apps, GuidePage.Place, GuidePage.HowTo, GuidePage.Tips];
    // The reminder line in the progress window.
    internal static bool ShowSkillHint(PanelSettings settings, bool skillInstalled) =>
        settings.Division && !settings.DivisionSeen && !settings.SkillHintDismissed && !skillInstalled;
    // The first-run window opens once: until the user has closed it.
    internal static bool ShowAtStartup(PanelSettings settings) => !settings.GuideSeen;
}

internal enum GuideKeyAction { None, Close, Primary, Back, Toggle }

internal static class GuideKeys
{
    internal static GuideKeyAction Map(System.Windows.Input.Key key, GuidePage page) => key switch
    {
        System.Windows.Input.Key.Escape => GuideKeyAction.Close,
        System.Windows.Input.Key.Enter => GuideKeyAction.Primary,
        System.Windows.Input.Key.Space => GuideKeyAction.Toggle,
        System.Windows.Input.Key.Left or System.Windows.Input.Key.BrowserBack => GuideKeyAction.Back,
        _ => GuideKeyAction.None
    };
}

// Which of the division method's "use" values the chosen apps ask for.
internal enum GuideUse { Both, Claude, Codex, Ask }

// The first page: which of the three AI apps the keypad shows. Pure rules; the window only draws them.
internal static class AppChoice
{
    internal static readonly ImmutableArray<TargetApp> Choices = [TargetApp.Claude, TargetApp.Codex, TargetApp.Nimbalyst];
    // What is shown now: a saved choice wins, otherwise the apps that were found.
    internal static ImmutableHashSet<TargetApp> Initial(PanelSettings settings, IEnumerable<AppDefinition> installed)
    {
        var found = installed.ToArray();
        return Choices.Where(id => settings.AppVisibility.TryGetValue(id.Id, out var shown) ? shown : found.Any(a => a.Id == id && !a.Hidden)).ToImmutableHashSet();
    }
    // Only the three apps are written; added apps and every other setting stay as they were.
    internal static PanelSettings Apply(PanelSettings settings, IEnumerable<TargetApp> selected)
    {
        var chosen = selected.ToHashSet(); var map = settings.AppVisibility;
        foreach (var id in Choices) map = map.SetItem(id.Id, chosen.Contains(id));
        return settings with { AppVisibility = map };
    }
    internal static GuideUse Use(IEnumerable<TargetApp> selected)
    {
        var chosen = selected.ToHashSet(); var claude = chosen.Contains(TargetApp.Claude); var codex = chosen.Contains(TargetApp.Codex);
        return claude && codex ? GuideUse.Both : claude ? GuideUse.Claude : codex ? GuideUse.Codex : GuideUse.Ask;
    }
}

// What the launcher adds to the text of a new chat, and whether it asks.
internal enum RoleChoice { JustDo, UseRoles }
internal static class RoleChoices
{
    internal static bool Available(PanelSettings settings, bool skillInstalled) => settings.Division && skillInstalled;
    // A change from the menu asks the AI to change its side only when the method is on and installed.
    internal static RoleChoice Default(DivisionStartMode start) => start == DivisionStartMode.Auto ? RoleChoice.UseRoles : RoleChoice.JustDo;
    internal static string Compose(string text, bool available, RoleChoice choice, DivisionStartMode start, TargetApp host)
    {
        if (!available || string.IsNullOrWhiteSpace(text)) return text;
        if (choice == RoleChoice.UseRoles) return text + "\n" + Loc.Format("launcher.roles.useText", PublicLinks.RepoFor(host));
        return start == DivisionStartMode.Manual ? text : text + "\n" + Loc.Get("launcher.roles.directText");
    }
}

// Looks for the installed division method by folder name only; no file inside is opened.
internal sealed class SkillDetector(Func<string> home, Func<string, IEnumerable<string>> childFolders)
{
    internal static SkillDetector Default { get; } = new(() => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ChildFolders);
    private static readonly string[] Roots = [".claude", ".codex", ".agents"];
    internal bool IsInstalled()
    {
        var user = home();
        if (string.IsNullOrWhiteSpace(user)) return false;
        return Roots.Any(root => childFolders(Path.Combine(user, root, "skills"))
            .Any(name => name.StartsWith(PublicLinks.PolicyRepo, StringComparison.OrdinalIgnoreCase)));
    }
    private static IEnumerable<string> ChildFolders(string path)
    {
        try { return Directory.EnumerateDirectories(path).Select(Path.GetFileName).OfType<string>().ToArray(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }
}

// The two built-in prompts. Text lives in embedded resources (prompt-*-zh/en.txt); a line that starts with "@." is a numbered
// step and "@name." is a numbered step that is dropped, with the numbers closing up, when that value is empty.
internal static class GuidePrompt
{
    internal enum Kind { Setup, Skill }
    private static readonly Regex Step = new(@"^@(\w*)\. (.*)$");

    internal static string Template(Kind kind, bool chinese)
    {
        using var stream = AppCatalog.Resource("prompt-" + (kind == Kind.Setup ? "setup" : "skill") + (chinese ? "-zh.txt" : "-en.txt"));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().Replace("\r\n", "\n").TrimEnd('\n');
    }

    internal static string Render(string template, IReadOnlyDictionary<string, string> values)
    {
        var lines = new List<string>(); var number = 0;
        foreach (var line in template.Split('\n'))
        {
            var step = Step.Match(line);
            var text = line;
            if (step.Success)
            {
                var needs = step.Groups[1].Value;
                if (needs.Length > 0 && string.IsNullOrEmpty(values.GetValueOrDefault(needs))) continue;
                text = ++number + ". " + step.Groups[2].Value;
            }
            lines.Add(Regex.Replace(text, @"\{(\w+)\}", m => values.TryGetValue(m.Groups[1].Value, out var value) ? value : m.Value));
        }
        return string.Join("\n", lines);
    }

    // Only the program version, Windows version, language, app names and states; never a path, a name of the user, a title or an account.
    internal static string Setup(GuideFacts facts, string version, string windows, string? docsUrl = null)
    {
        var comma = Loc.Get("list.separator");
        string State(AppReadiness s) => Loc.Get("guide.p.state." + s.ToString().ToLowerInvariant());
        var publicApps = facts.Apps.Where(a => !a.App.Manual && AppCatalog.BuiltIn(a.App.Id) is not null).ToArray();
        var names = publicApps.Select(a => Loc.Format("guide.p.app", Name(a.App.Id), State(a.State))).ToList();
        var other = facts.Apps.Length - publicApps.Length;
        if (other > 0) names.Add(Loc.Format(other == 1 ? "guide.p.customOne" : "guide.p.customMany", other));
        var apps = names.Count == 0 ? Loc.Get("guide.p.noApps") : string.Join(comma, names);
        var usage = publicApps.Where(a => a.Usage != UsageState.None).Select(a => Loc.Format("guide.p.usage", Name(a.App.Id), Loc.Get("guide.p.usage." + a.Usage.ToString().ToLowerInvariant()))).ToArray();
        var missing = new List<string>();
        if (facts.Apps.Length == 0) missing.Add(Loc.Get("guide.p.noApps"));
        foreach (var a in publicApps)
        {
            if (a.State == AppReadiness.NeedsLogin) missing.Add(Loc.Format("guide.p.miss.login", Name(a.App.Id)));
            if (a.State == AppReadiness.CannotRead) missing.Add(Loc.Format("guide.p.miss.read", Name(a.App.Id)));
            if (a.Usage == UsageState.Off) missing.Add(Loc.Format("guide.p.miss.usage", Name(a.App.Id)));
        }
        var values = new Dictionary<string, string>
        {
            ["version"] = version, ["windows"] = windows, ["language"] = Loc.Get("guide.p.language"), ["apps"] = apps,
            ["quota"] = usage.Length == 0 ? Loc.Get("guide.p.none") : string.Join(comma, usage),
            ["missing"] = missing.Count == 0 ? Loc.Get("guide.p.none") : string.Join(comma, missing),
            ["docsUrl"] = docsUrl ?? ""
        };
        return Render(Template(Kind.Setup, Loc.IsChinese), values);
    }

    // One step sets "use" from the chosen apps and "start" from the big-task choice.
    internal static string Setting(GuideUse use, DivisionStartMode start) =>
        Loc.Format("prompt.set." + use.ToString().ToLowerInvariant(), DivisionStarts.Name(start));
    internal static string Skill(TargetApp host, GuideUse use = GuideUse.Both, DivisionStartMode start = DivisionStartMode.Ask) => Render(Template(Kind.Skill, Loc.IsChinese),
        new Dictionary<string, string> { ["host"] = Name(host), ["repo"] = PublicLinks.RepoFor(host), ["setting"] = Setting(use, start) });
    private static string Name(TargetApp app) => AppCatalog.BuiltIn(app)?.DisplayName ?? Loc.Get("app.name");
}

internal static class WorkModeRules
{
    internal static bool HasDivision(IEnumerable<WorkGroup> groups) => groups.Any(g => !g.IsUnassigned &&
        g.Assignments.Any(a => a.Link is WorkLink.Confirmed or WorkLink.Inferred &&
            (a.StartedAt is not null || a.EndedAt is not null || a.Status is
                WorkStatus.Active or WorkStatus.Waiting or WorkStatus.Done or WorkStatus.Failed or WorkStatus.Aborted)));
}
