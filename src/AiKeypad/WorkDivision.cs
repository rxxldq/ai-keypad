using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;

namespace AiKeypad;

internal enum WorkLink { Confirmed, Inferred, Unconfirmed }
internal sealed record WorkPerson(string DisplayName, string ModelId, bool Observed, string Effort);
internal sealed record WorkPlanStep(string Text, string Status);
internal sealed record WorkAssignment(string Key, WorkPerson Who, string What, string Role, string Status,
    DateTimeOffset? StartedAt, DateTimeOffset? EndedAt, WorkLink Link, string ParentName)
{ public DateTimeOffset? DispatchedAt { get; init; } }
internal sealed record WorkGroup(string Key, string Title, string Project, string ProjectPath, string App,
    WorkPerson Manager, string Status, DateTimeOffset? StartedAt, DateTimeOffset Activity,
    ImmutableArray<WorkPlanStep> PlanSteps, int PlanDone, int PlanTotal, ImmutableArray<WorkAssignment> Assignments)
{
    public string ManagerWhat { get; init; } = "";
    // A standalone `codex exec`: its title is the task card's heading (or the prompt's first sentence), never the thread title.
    public bool IsExec { get; init; }
    public bool IsUnassigned => Key.StartsWith("route:", StringComparison.Ordinal);
}

// Pure projection. No clock, filesystem, logging, process state or UI access.
internal static class WorkDivision
{
    internal static string ModelName(string id)
    {
        var gpt = Regex.Match(id, @"^gpt-(\d+(?:\.\d+)?)-([a-z][a-z0-9]*)$", RegexOptions.CultureInvariant);
        if (gpt.Success) return "GPT-" + gpt.Groups[1].Value + " " + char.ToUpperInvariant(gpt.Groups[2].Value[0]) + gpt.Groups[2].Value[1..];
        var claude = Regex.Match(id, @"^claude-([a-z]+)-(\d+)-(\d+)$", RegexOptions.CultureInvariant);
        if (claude.Success) return char.ToUpperInvariant(claude.Groups[1].Value[0]) + claude.Groups[1].Value[1..] + " " + claude.Groups[2].Value + "." + claude.Groups[3].Value;
        return id;
    }
    internal static string OneLine(string? value, int limit = 100)
    {
        foreach (var raw in (value ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim().TrimStart('#', ' ', '*', '-', '>');
            if (Regex.IsMatch(line, @"^(你是.*?(worker|工作者|执行者)|you are .*?worker)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                var split = line.IndexOfAny(['，', '。', '；']);
                if (split < 0) continue;
                line = line[(split + 1)..].Trim();
            }
            line = Regex.Replace(line, @"\s+", " ");
            if (line.Length > 0) return string.Concat(line.EnumerateRunes().Take(limit).Select(r => r.ToString()));
        }
        return "";
    }
    internal static string CleanPath(string path)
    {
        var clean = path.Replace('/', '\\').Trim();
        if (clean.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) clean = @"\\" + clean[8..];
        else if (clean.StartsWith(@"\\?\", StringComparison.Ordinal)) clean = clean[4..];
        return clean.TrimEnd('\\');
    }
    private static string Project(WorkMonitorTask t) => CleanPath(t.ProjectPath.Length > 0 ? t.ProjectPath : t.Project == WorkStatus.UnknownValue ? "" : t.Project);
    private static bool SameProject(string a, string b) => a.Length > 0 && b.Length > 0 && CleanPath(a).Equals(CleanPath(b), StringComparison.OrdinalIgnoreCase);
    private static string ShortProject(string path) => path.Split('\\').LastOrDefault() is { Length: > 0 } name ? name : "";
    private static WorkPerson Person(WorkMonitorTask t) => new(ModelName(t.ModelId.Length > 0 ? t.ModelId : WorkStatus.UnknownValue), t.ModelId, t.ModelObserved || t.ModelFromThread, t.Effort);
    private static bool Active(WorkMonitorTask t) => t.Status is WorkStatus.Running or WorkStatus.Pending or WorkStatus.Awaiting;
    private static bool Finished(WorkMonitorTask t) => WorkStatus.IsFinished(t.Status);
    private static bool Recent(DateTimeOffset time, DateTimeOffset now, TimeSpan age) => time <= now && now - time <= age;
    private static string Status(WorkMonitorTask t) => t.Status switch
    {
        WorkStatus.Running => WorkStatus.Active, WorkStatus.Pending or WorkStatus.Awaiting => WorkStatus.Waiting,
        _ when WorkStatus.IsEnded(t.Status) => WorkStatus.Done,
        _ when WorkStatus.IsError(t.Status) => WorkStatus.Failed,
        _ when WorkStatus.IsAborted(t.Status) => WorkStatus.Aborted,
        _ => WorkStatus.Unconfirmed
    };
    private static string Role(string kind) => kind.ToLowerInvariant() switch
    {
        "implementation" or "implement" or "implementer" or "execution" => WorkStatus.RoleImplementation,
        "review" or "reviewer" or "code-review" or "design-cross-review" => WorkStatus.RoleReview,
        "evaluation" or "evaluator" => WorkStatus.RoleEvaluation,
        "design" or "designer" or "visual-design" => WorkStatus.RoleDesign,
        "research" or "researcher" or "explorer" or "investigation" => WorkStatus.RoleResearch,
        "other" => WorkStatus.RoleOther, _ => ""
    };
    private static bool InWindow(DateTimeOffset time, WorkMonitorTask manager, DateTimeOffset now) =>
        manager.StartedAt is { } start && time >= start && time <= (manager.EndedAt ?? now);
    private static bool ManagerMatches(WorkMonitorRoute route, WorkMonitorTask t) => route.ManagerId.Length > 0 &&
        (route.ManagerId == t.Id || route.ManagerId == t.Key || route.ManagerId == t.ProviderSessionId || route.ManagerId == t.ModelId);
    private static bool ModelMatches(WorkMonitorRoute route, WorkMonitorTask t) => t.ModelObserved && t.ModelId.Length > 0 &&
        string.Equals(route.Model, t.ModelId, StringComparison.OrdinalIgnoreCase) &&
        (route.Effort.Length == 0 || route.Effort == WorkStatus.UnknownValue || route.Effort == t.Effort);
    private static bool RouteMatches(WorkMonitorRoute route, WorkMonitorTask t, DateTimeOffset now) =>
        route.State == "READY" && ModelMatches(route, t) && SameProject(route.Project, Project(t)) &&
        t.StartedAt is { } start && route.Time <= start && start <= now && start - route.Time <= TimeSpan.FromMinutes(10);

    // A dispatch owns a route only when task id, phase and project all agree. A card that named no phase or project says
    // nothing about it, so that part is not compared; two projects reusing one task id are told apart by the card's project.
    private static bool Owns(DispatchEvidence dispatch, WorkMonitorRoute route) =>
        dispatch.TaskId.Length > 0 && dispatch.TaskId == route.Task && SamePhase(dispatch.Phase, route.Phase) &&
        (dispatch.Project.Length == 0 || SameProject(dispatch.Project, route.Project));

    private static bool SamePhase(string a, string b) => a.Length == 0 || b.Length == 0 || a == b;

    private static ImmutableArray<WorkPlanStep> Plan(WorkMonitorTask task) => task.Plan.Select(p => new WorkPlanStep(p.Content, p.Status switch
    {
        "completed" or "done" => WorkStatus.Done, "in_progress" or "doing" => WorkStatus.Doing, "pending" or "todo" => WorkStatus.Todo, _ => p.Status
    })).ToImmutableArray();

    // Conversation titles replace thread titles, except for a standalone exec whose title already came from its task.
    internal static ImmutableArray<WorkGroup> Rename(IEnumerable<WorkGroup> groups, IEnumerable<Conversation> conversations)
    {
        var all = conversations.ToArray();
        return groups.Select(g => !g.IsExec && all.FirstOrDefault(c => c.Key == g.Key) is { } c ? g with { Title = c.Title } : g).ToImmutableArray();
    }

    internal static ImmutableArray<WorkGroup> Progress(WorkMonitorSnapshot snapshot) => snapshot.Tasks.Where(t => t.Plan.Count > 0)
        .Select(t =>
        {
            var steps = Plan(t);
            return new WorkGroup(t.Key, "", "", "", "", new("", "", false, ""), "", null, default,
                steps, steps.Count(s => s.Status == WorkStatus.Done), steps.Length, []);
        }).ToImmutableArray();

    internal static ImmutableArray<WorkGroup> Build(WorkMonitorSnapshot snapshot, DateTimeOffset now)
    {
        var tasks = snapshot.Tasks.GroupBy(t => t.Key).Select(g => g.OrderByDescending(t => t.Activity).First()).OrderBy(t => t.Key, StringComparer.Ordinal).ToArray();
        var byId = tasks.GroupBy(t => (t.Host, t.Id)).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
        var parent = new Dictionary<string, string>();
        foreach (var t in tasks)
            if (t.ParentId.Length > 0 && byId.TryGetValue((t.Host, t.ParentId), out var p) && p.Key != t.Key) parent[t.Key] = p.Key;
        string Root(string key)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (parent.TryGetValue(key, out var next))
            { if (!seen.Add(key)) return seen.Order(StringComparer.Ordinal).First(); key = next; }
            return key;
        }
        var roots = tasks.ToDictionary(t => t.Key, t => Root(t.Key));
        var dispatches = tasks.Where(t => t.Host == "Claude").SelectMany(t => t.Dispatches.Select(d => (Manager: t, Dispatch: d))).ToArray();
        var explicitLinks = new Dictionary<string, (string Manager, WorkLink Link, DispatchEvidence Dispatch)>();
        foreach (var item in dispatches.OrderBy(x => x.Dispatch.Time))
        {
            var d = item.Dispatch;
            var candidates = tasks.Where(t => t.Host == "Codex" && (d.ThreadId.Length > 0 ? t.Id == d.ThreadId :
                d.Model.Length > 0 && t.SessionStartedAt is { } start && start >= d.Time && start - d.Time <= TimeSpan.FromSeconds(20) &&
                SameProject(Project(t), d.Cwd) && t.ModelId.Length > 0 && t.ModelId.Equals(d.Model, StringComparison.OrdinalIgnoreCase))).ToArray();
            if (candidates.Length == 1) explicitLinks[candidates[0].Key] = (item.Manager.Key, d.ThreadId.Length > 0 ? WorkLink.Confirmed : WorkLink.Inferred, d);
        }
        foreach (var link in explicitLinks) parent[link.Key] = link.Value.Manager;
        bool ExecutionConfirms(WorkMonitorTask task, WorkMonitorRoute route)
        {
            if (task.StartedAt is not { } start || start <= route.Time || start > now) return false;
            var linked = explicitLinks.TryGetValue(task.Key, out var link);
            var phase = linked ? link.Dispatch.Phase : "";
            if (linked && phase.Length == 0 && task.TaskId.Length > 0)
            {
                phase = dispatches.Where(d => d.Manager.Key == link.Manager && d.Dispatch.TaskId == task.TaskId &&
                        d.Dispatch.Phase.Length > 0 && d.Dispatch.Time <= link.Dispatch.Time && d.Dispatch.Time <= start &&
                        (d.Dispatch.Project.Length == 0 || SameProject(d.Dispatch.Project, Project(task))))
                    .OrderByDescending(d => d.Dispatch.Time).FirstOrDefault().Dispatch?.Phase ?? "";
            }
            if (!SamePhase(phase, route.Phase)) return false;
            return RouteMatches(route, task, now) || (task.ModelObserved && task.ModelId == route.Model &&
                ((task.TaskId == route.Task && SameProject(Project(task), route.Project)) ||
                 linked && (Owns(link.Dispatch, route) || task.TaskId == route.Task &&
                     dispatches.Any(d => d.Manager.Key == link.Manager && Owns(d.Dispatch, route)))));
        }
        roots = tasks.ToDictionary(t => t.Key, t => Root(t.Key));
        var managers = tasks.Where(t => roots[t.Key] == t.Key && t.Source != "exec" && Active(t)).ToArray();
        var inferred = new HashSet<string>();
        foreach (var exec in tasks.Where(t => t.Source == "exec" && t.ParentId.Length == 0 && roots[t.Key] == t.Key))
        {
            if (exec.StartedAt is not { } started) continue;
            var matchingRoutes = snapshot.Routes.Where(r => RouteMatches(r, exec, now)).ToArray();
            var candidates = managers.Where(m => InWindow(started, m, now) && matchingRoutes.Any(r =>
                SameProject(Project(m), Project(exec)) || (m.Host == "Claude" && ManagerMatches(r, m) && InWindow(r.Time, m, now)))).ToArray();
            if (candidates.Length != 1) continue;
            var old = roots[exec.Key]; foreach (var key in roots.Where(p => p.Value == old).Select(p => p.Key).ToArray()) roots[key] = candidates[0].Key;
            inferred.Add(exec.Key);
        }
        var groups = new List<WorkGroup>();
        foreach (var component in tasks.GroupBy(t => roots[t.Key]))
        {
            var root = tasks.Single(t => t.Key == component.Key); var members = component.ToArray();
            var alive = members.Any(Active);
            var ended = members.Where(Finished).OrderByDescending(t => t.EndedAt ?? t.Activity).FirstOrDefault();
            var ownedReady = snapshot.Routes.Any(r => r.State == "READY" && Recent(r.Time, now, TimeSpan.FromMinutes(10)) && dispatches.Any(d => Owns(d.Dispatch, r) && roots[d.Manager.Key] == component.Key));
            if (!alive && !ownedReady && (ended is null || !Recent(ended.EndedAt ?? ended.Activity, now, TimeSpan.FromMinutes(30)))) continue;
            var path = Project(root);
            var routePaths = snapshot.Routes.Where(r => ManagerMatches(r, root) && InWindow(r.Time, root, now)).Select(r => CleanPath(r.Project)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (root.Host == "Claude" && routePaths.Length == 1) path = routePaths[0];
            var steps = Plan(root);
            var assignments = members.Where(t => t.Key != root.Key).Select(t =>
            {
                var routeKinds = snapshot.Routes.Where(r => RouteMatches(r, t, now)).Select(r => Role(r.Kind)).Where(k => k.Length > 0).Distinct().ToArray();
                var role = Role(t.Role); if (role.Length == 0 && routeKinds.Length == 1) role = routeKinds[0];
                var parentName = parent.TryGetValue(t.Key, out var pk) ? tasks.Single(p => p.Key == pk).Title : root.Title;
                return new WorkAssignment(t.Key, Person(t), OneLine(explicitLinks.TryGetValue(t.Key, out var evidence) && evidence.Dispatch.What.Length > 0 ? evidence.Dispatch.What : t.TaskTitle.Length > 0 ? t.TaskTitle : t.Description.Length > 0 ? t.Description : t.Title, 40), role, Status(t),
                    t.StartedAt, t.EndedAt, explicitLinks.TryGetValue(t.Key, out var linked) ? linked.Link : inferred.Contains(t.Key) ? WorkLink.Inferred : WorkLink.Confirmed, OneLine(parentName));
            }).OrderBy(a => WorkStatus.IsLive(a.Status) ? 0 : 1)
                .ThenByDescending(a => WorkStatus.IsLive(a.Status) ? a.StartedAt ?? DateTimeOffset.MinValue : a.EndedAt ?? a.StartedAt ?? DateTimeOffset.MinValue)
                .ThenBy(a => a.Key, StringComparer.Ordinal).ToImmutableArray();
            groups.Add(new(root.Key, OneLine(root.Source == "exec" && root.TaskTitle.Length > 0 ? root.TaskTitle : root.Title), ShortProject(path), path, root.Host, Person(root),
                alive ? members.Any(t => t.Status is WorkStatus.Pending or WorkStatus.Awaiting) ? WorkStatus.Waiting : WorkStatus.Active : ended is null ? WorkStatus.Unconfirmed : Status(ended),
                root.StartedAt, members.Max(t => t.Activity), steps, steps.Count(s => s.Status == WorkStatus.Done), steps.Length, assignments) { ManagerWhat = OneLine(root.TaskTitle.Length > 0 ? root.TaskTitle : root.Description, 40), IsExec = root.Source == "exec" });
        }
        foreach (var route in snapshot.Routes.Where(r => r.State == "READY" && Recent(r.Time, now, TimeSpan.FromMinutes(10))).OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            var owner = dispatches.Where(d => Owns(d.Dispatch, route)).OrderByDescending(d => d.Dispatch.Time).FirstOrDefault();
            if (tasks.Any(t => ExecutionConfirms(t, route))) continue;
            var candidates = owner.Manager is not null ? groups.Where(g => g.Key == roots[owner.Manager.Key]).ToArray() : groups.Where(g => g.StartedAt is { } start && route.Time >= start &&
                WorkStatus.IsLive(g.Status) && (SameProject(g.ProjectPath, route.Project) || tasks.Any(t => t.Key == g.Key && ManagerMatches(route, t)))).ToArray();
            var person = new WorkPerson(ModelName(route.Model), route.Model, false, route.Effort);
            var assignment = new WorkAssignment("route:" + route.Key, person, OneLine(route.Task, 40), Role(route.Kind), WorkStatus.Unconfirmed, null, null, WorkLink.Unconfirmed, candidates.Length == 1 ? candidates[0].Title : "") { DispatchedAt = route.Time };
            if (candidates.Length == 1)
            {
                var group = candidates[0]; var index = groups.IndexOf(group);
                groups[index] = group with { Assignments = group.Assignments.Add(assignment) };
            }
            else
            {
                var path = CleanPath(route.Project);
                groups.Add(new("route:" + route.Key, OneLine(route.Task), ShortProject(path), path, WorkStatus.RouteApp,
                    new(ModelName(route.ManagerModel.Length > 0 ? route.ManagerModel : WorkStatus.UnknownValue), route.ManagerModel, false, ""),
                    WorkStatus.Unconfirmed, null, route.Time, [], 0, 0, [assignment]));
            }
        }
        return groups.OrderBy(g => WorkStatus.IsLive(g.Status) ? 0 : g.Status == WorkStatus.Unconfirmed ? 1 : 2)
            .ThenByDescending(g => g.Activity).ThenBy(g => g.Key, StringComparer.Ordinal).ToImmutableArray();
    }
}
