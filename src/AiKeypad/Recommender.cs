using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;

namespace AiKeypad;

public static class RecommendationText
{
    private static readonly Regex Parts = new(@"[\p{IsCJKUnifiedIdeographs}]+|[a-z0-9]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    public static string Normalize(string input) => string.Concat((input ?? "").Normalize(NormalizationForm.FormKC).ToLowerInvariant().Where(char.IsLetterOrDigit));
    public static ImmutableArray<string> Tokens(string input)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match part in Parts.Matches((input ?? "").Normalize(NormalizationForm.FormKC).ToLowerInvariant()))
        {
            var text = part.Value;
            if (text[0] is >= '\u4e00' and <= '\u9fff')
            { for (var i = 0; i < text.Length - 1; i++) result.Add(text.Substring(i, 2)); }
            else result.Add(text);
        }
        return result.Order(StringComparer.Ordinal).ToImmutableArray();
    }
}
public enum RecommendationKind { Project, Conversation, NewProject, DirectConversation }
public sealed record Recommendation(RecommendationKind Kind, TargetApp App, string Title, string Reason, double Score,
    ProjectEntry? Project = null, Conversation? Conversation = null, string? SuggestedName = null);
public sealed record RecommendationRequest(string Input, ProjectSnapshot Projects, ConversationSnapshot Conversations, QuotaSnapshot Quotas, DateTimeOffset Now)
{
    internal IReadOnlyList<AppDefinition> Apps { get; init; } = AppCatalog.BuiltIns;
}

public static class Recommender
{
    private static readonly string[] LongProjectTerms = ["大项目", "大project", "做一个", "开发", "从零", "长期", "系统", "平台", "app", "网站"];
    public static ImmutableArray<Recommendation> Recommend(RecommendationRequest request)
    {
        var query = RecommendationText.Normalize(request.Input); var tokens = RecommendationText.Tokens(request.Input).ToHashSet();
        if (query.Length == 0)
        {
            var waiting = request.Conversations.Recent.Where(c => c.Status == ConversationStatus.Waiting).OrderByDescending(c => c.Activity)
                .Select(c => Continue(c, Loc.Get("rec.waiting"), 100));
            var recent = request.Projects.Projects.Select(p => new Recommendation(RecommendationKind.Project, p.App, p.Name, Loc.Get("rec.recentProject"), Recency(p.LastUsed, request.Now), p))
                .Concat(request.Conversations.Recent.Where(c => c.Status != ConversationStatus.Waiting).Select(c => Continue(c, Loc.Get("rec.recentChat"), Recency(c.Activity, request.Now))))
                .OrderByDescending(r => r.Score);
            return waiting.Concat(recent).Take(4).ToImmutableArray();
        }
        var conversationTexts = request.Conversations.Recent.Select(c => (Conversation: c, Title: RecommendationText.Normalize(c.Title), Tokens: RecommendationText.Tokens(c.Title))).ToArray();
        var projects = new List<Recommendation>();
        foreach (var project in request.Projects.Projects)
        {
            var score = 0d; string? reason = null;
            foreach (var word in project.Keywords)
            {
                var keyword = RecommendationText.Normalize(word);
                if (keyword.Length >= 2 && query.Contains(keyword, StringComparison.Ordinal))
                { score += 25 + Math.Min(20, keyword.Length * 2); reason ??= Loc.Format("rec.mentionedWord", word); }
            }
            var name = RecommendationText.Normalize(project.Name);
            if (name.Length > 1 && query.Contains(name, StringComparison.Ordinal)) { score += 65; reason = Loc.Format("rec.mentionedProject", project.Name); }
            else
            {
                var overlap = RecommendationText.Tokens(project.Name).Count(tokens.Contains);
                if (overlap > 0) { score += Math.Min(30, overlap * 10); reason ??= Loc.Get("rec.similarName"); }
            }
            var titleMatch = conversationTexts.Where(c => c.Conversation.App == project.App &&
                (c.Conversation.ProjectId == project.Id || (name.Length > 1 && c.Title.Contains(name, StringComparison.Ordinal))))
                .Select(c => Similarity(tokens, c.Tokens)).DefaultIfEmpty(0).Max();
            if (titleMatch >= .2) { score += titleMatch * 30; reason ??= Loc.Get("rec.similarChats"); }
            var learned = request.Projects.Preferences.Where(p => p.ProjectKey == project.Key && tokens.Contains(p.Keyword)).Sum(p => Math.Min(10, p.Count));
            if (learned > 0) { score += Math.Min(30, learned * 3); reason ??= Loc.Get("rec.learned"); }
            if (score < 15) continue; // recency alone must never fabricate a match
            score += Recency(project.LastUsed, request.Now);
            projects.Add(new(RecommendationKind.Project, project.App, project.Name, reason!, score, project));
        }
        var result = projects.OrderByDescending(p => p.Score).ToList();
        var longProject = LongProjectTerms.Any(query.Contains);
        if (longProject && (result.Count == 0 || result[0].Score < 40) &&
            request.Apps.FirstOrDefault(a => a.Has(AppCapability.NewProject)) is { } projectApp)
        {
            var name = NewProjectPlanner.NameFromInput(request.Input);
            result.Insert(0, new(RecommendationKind.NewProject, projectApp.Id, Loc.Format("rec.newProjectTitle", projectApp.DisplayName, name), Loc.Get("rec.longProject"), 60, SuggestedName: name));
        }
        var conversation = conversationTexts.Select(c => (c.Conversation, Similarity: Similarity(tokens, c.Tokens)))
            .Where(p => p.Similarity >= .3).OrderByDescending(p => p.Similarity).ThenByDescending(p => p.Conversation.Activity).FirstOrDefault();
        if (conversation.Conversation is not null) result.Add(Continue(conversation.Conversation, Loc.Get("rec.similarConversation"), conversation.Similarity * 50));
        if (result.Count == 0)
        {
            var best = request.Apps.Where(app => app.Has(AppCapability.Direct)).OrderByDescending(app =>
                request.Quotas.Accounts.FirstOrDefault(q => q.App == app.Id)?.FiveHourRemaining ?? -1).FirstOrDefault();
            if (best is not null)
                result.Add(new(RecommendationKind.DirectConversation, best.Id, Loc.Format("rec.newChatIn", best.DisplayName), Loc.Get("rec.noProject"), 0));
        }
        return result.Take(4).ToImmutableArray();
    }
    private static Recommendation Continue(Conversation c, string reason, double score) => new(RecommendationKind.Conversation, c.App, Loc.Format("rec.continue", c.DisplayTitle), reason, score, Conversation: c);
    private static double Recency(DateTimeOffset time, DateTimeOffset now) => time == DateTimeOffset.MinValue ? 0 : 5 / (1 + Math.Max(0, (now - time).TotalDays));
    private static double Similarity(HashSet<string> query, ImmutableArray<string> title) => query.Count == 0 || title.Length == 0 ? 0 : (double)title.Count(query.Contains) / Math.Max(query.Count, title.Length);
}

public sealed class RecommendationService
{
    private readonly SemaphoreSlim _gate = new(1);
    private ImmutableArray<Recommendation> _current = [];
    public ImmutableArray<Recommendation> Current => _current;
    public event Action<ImmutableArray<Recommendation>>? Changed;
    public Task<ImmutableArray<Recommendation>> UpdateAsync(RecommendationRequest request, CancellationToken token = default) => Task.Run(async () =>
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var next = Recommender.Recommend(request);
            if (!_current.SequenceEqual(next)) { _current = next; Changed?.Invoke(next); }
            return _current;
        }
        finally { _gate.Release(); }
    }, token);
}
