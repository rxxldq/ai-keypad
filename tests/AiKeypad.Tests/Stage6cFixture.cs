using System.Collections.Immutable;
using AiKeypad;

namespace AiKeypad.Tests;

// The same shapes as Fixture, with invented English content (titles, plans and task texts are the user's own words and are never translated).
internal static class FixtureEn
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;
    internal static readonly ImmutableArray<Conversation> Conversations = [
        new(TargetApp.Codex, "web", "New homepage", ConversationStatus.Waiting, Now), new(TargetApp.Claude, "keypad", "AI Keypad redesign", ConversationStatus.Running, Now, ProjectId: "keypad"),
        new(TargetApp.Nimbalyst, "index", "Sync project index", ConversationStatus.Error, Now), new(TargetApp.Claude, "policy", "Model policy tidy-up", ConversationStatus.Running, Now),
        new(TargetApp.Codex, "export", "Export reading list", ConversationStatus.Completed, Now), new(TargetApp.Nimbalyst, "bike", "Weekend bike route", ConversationStatus.Idle, Now) ];
    private static WorkPerson Person(string model, string effort = "medium") => new(WorkDivision.ModelName(model), model, true, effort);
    private static WorkAssignment Assignment(string key, string model, string what, string role, string state, int minutes, WorkLink link = WorkLink.Confirmed) =>
        new(key, Person(model, model.Contains("astra") || model.StartsWith("claude") ? "medium" : "high"), what, role, state, link == WorkLink.Unconfirmed ? null : Now.AddMinutes(-minutes), state == WorkStatus.Done ? Now : null, link, "") { DispatchedAt = link == WorkLink.Unconfirmed ? Now.AddMinutes(-1) : null };
    internal static readonly ImmutableArray<WorkGroup> Groups = [
        new("Claude:keypad", "AI Keypad redesign", "", "", "Claude", Person("claude-opus-5-5"), WorkStatus.Active, Now.AddMinutes(-24), Now,
            [new("Find where work stopped", WorkStatus.Done), new("Review both designs", WorkStatus.Done), new("Design the UI", WorkStatus.Doing), new("Build it into the app", WorkStatus.Todo), new("Review and install", WorkStatus.Todo)], 2, 5,
            [Assignment("data", "gpt-6.1-sol", "Fill in task and role data", WorkStatus.RoleImplementation, WorkStatus.Active, 12), Assignment("design", "gpt-6.3-astra", "Review both designs", WorkStatus.RoleEvaluation, WorkStatus.Done, 6), Assignment("review", "gpt-6.1-sol", "Second check of the data", WorkStatus.RoleReview, WorkStatus.Unconfirmed, 0, WorkLink.Unconfirmed)]) { ManagerWhat = "Plan, design, check" },
        new("Codex:web", "New homepage", "", "", "Codex", Person("gpt-6.2-sol", "high"), WorkStatus.Waiting, Now.AddMinutes(-3), Now,
            [new("Rewrite copy", WorkStatus.Done), new("Replacing images", WorkStatus.Doing), new("Check on mobile", WorkStatus.Todo)], 1, 3,
            [Assignment("copy", "claude-sonnet-5-5", "Rewrite homepage copy", WorkStatus.RoleImplementation, WorkStatus.Done, 4)]) { ManagerWhat = "Plan and check" },
        new("Claude:policy", "Model policy tidy-up", "", "", "Claude", Person("claude-opus-5-5"), WorkStatus.Active, Now.AddMinutes(-40), Now,
            [new("First 4 steps done", WorkStatus.Done), new("Review changes only", WorkStatus.Doing), new("Install", WorkStatus.Todo)], 4, 6,
            [Assignment("fix", "claude-sonnet-5-5", "Fix review comments", WorkStatus.RoleImplementation, WorkStatus.Active, 8)]) { ManagerWhat = "Plan and check" } ];
    internal static readonly ImmutableArray<WorkGroup> LongGroups = [
        Groups[0] with
        {
            Key = "Claude:long", Title = "A long, large rework", StartedAt = Now.AddMinutes(-1746),
            PlanSteps = Enumerable.Range(1, 10).Select(i => new WorkPlanStep("Step " + i + ": " + (i < 5 ? "work already done" : "work still to do"), i < 5 ? WorkStatus.Done : i == 5 ? WorkStatus.Doing : WorkStatus.Todo)).ToImmutableArray(), PlanDone = 4, PlanTotal = 10,
            Assignments = Enumerable.Range(0, 9).Select(i => Assignment("long" + i, i % 2 == 0 ? "gpt-6.1-sol" : "claude-sonnet-5-5", "Description of independent task " + (i + 1), i % 3 == 0 ? WorkStatus.RoleImplementation : WorkStatus.RoleReview, i == 0 ? WorkStatus.Active : WorkStatus.Done, 20 + i * 70)).ToImmutableArray()
        },
        Groups[1] with { Key = "Codex:bare", Title = "A small task without a plan", PlanSteps = [], PlanDone = 0, PlanTotal = 0 } ];
    internal static readonly ImmutableArray<ProjectEntry> Projects = [new(TargetApp.Claude, "keypad", "AI Keypad", [], null, Now, true), new(TargetApp.Codex, "web", "Personal website", [], null, Now.AddMinutes(-5), true), new(TargetApp.Claude, "computer", "Device upkeep", [], null, Now.AddDays(-1), true), new(TargetApp.Nimbalyst, "app", "Budget app", [], null, Now.AddDays(-3), true), new(TargetApp.Claude, "job", "Career plan", [], null, Now.AddDays(-8), true)];
    internal static readonly QuotaSnapshot Quotas = new([new(TargetApp.Claude, 62, 38, null, null, Now, false, 0), new(TargetApp.Codex, 86, 54, null, null, Now, false, 0)], null);
    internal static readonly ImmutableArray<Recommendation> Recommendations = [
        new(RecommendationKind.Conversation, TargetApp.Claude, "Continue \"Proofread chapter three\"", "Waiting for you", 1, Conversation: new(TargetApp.Claude, "novel", "Proofread chapter three", ConversationStatus.Waiting, Now)),
        new(RecommendationKind.Conversation, TargetApp.Codex, "Continue \"Fix homepage language switch\"", "5 minutes ago", 1),
        new(RecommendationKind.Project, TargetApp.Nimbalyst, "Personal website", "Recent project", 1)];
    internal static PanelView Panel() => new() { Conversations = Conversations, Recent = Conversations.Add(new(TargetApp.Claude, "lag", "Keypad lag check", ConversationStatus.Idle, Now.AddDays(-1), ProjectId: "keypad")), Groups = Groups.Select(g => g.Key == "Claude:keypad" ? g with { Assignments = g.Assignments.Take(2).ToImmutableArray() } : g).ToImmutableArray(), Projects = Projects, Quotas = Quotas, Target = new(1, TargetApp.Claude) };
}
