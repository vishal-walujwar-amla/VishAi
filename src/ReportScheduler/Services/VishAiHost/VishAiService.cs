using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;
using VishAi.Brain;

namespace ReportScheduler.Services.VishAiHost;

public sealed record PageInfo(string? Path, string? Title, string? Heading, int? ServerId, string? Selection);
public sealed record ChatOutcome(long ConversationId, long MessageId, string Answer, IReadOnlyList<SourceRef> Sources, bool UsedWeb, string Kind);

/// <summary>
/// VishAI inside the console: stores what it has learned, builds the live context (fleet and alerts, read-only) and runs the brain with Claude. Everything it knows
/// lives in the organisation's own database.
/// </summary>
public sealed class VishAiService
{
    public const int MaxDocumentChars = 400_000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly IServiceScopeFactory _scopes;
    private readonly IVishAiModel _model;
    private readonly WebFetcher _web;
    private readonly FleetState _fleet;
    private readonly SemaphoreSlim _indexGate = new(1, 1);
    private RetrievalIndex? _index;

    public VishAiService(IServiceScopeFactory scopes, IVishAiModel model, WebFetcher web, FleetState fleet) { _scopes = scopes; _model = model; _web = web; _fleet = fleet; }

    private (IServiceScope Scope, AppDbContext Db) Open() { var s = _scopes.CreateScope(); return (s, s.ServiceProvider.GetRequiredService<AppDbContext>()); }

    // ------------------------------------------------------------------ settings
    public async Task<VishAiSettings> GetSettingsAsync(CancellationToken ct)
    {
        var (scope, db) = Open(); using (scope)
            return await db.VishAiSettings.AsNoTracking().FirstOrDefaultAsync(ct) ?? new VishAiSettings();
    }

    public async Task SaveSettingsAsync(VishAiSettings i, CancellationToken ct)
    {
        var (scope, db) = Open(); using (scope)
        {
            var s = await db.VishAiSettings.FirstOrDefaultAsync(ct);
            if (s is null) { s = new VishAiSettings { Id = 1 }; db.VishAiSettings.Add(s); }
            s.Enabled = i.Enabled; s.WebSearch = i.WebSearch; s.UpdatedUtc = DateTime.UtcNow;
            s.Name = string.IsNullOrWhiteSpace(i.Name) ? "VishAI" : i.Name.Trim()[..Math.Min(60, i.Name.Trim().Length)];
            s.Organisation = string.IsNullOrWhiteSpace(i.Organisation) ? "the organisation" : i.Organisation.Trim()[..Math.Min(120, i.Organisation.Trim().Length)];
            s.Instructions = string.IsNullOrWhiteSpace(i.Instructions) ? null : i.Instructions.Trim()[..Math.Min(4000, i.Instructions.Trim().Length)];
            await db.SaveChangesAsync(ct);
        }
    }

    // ------------------------------------------------------------------ knowledge
    public void InvalidateIndex() => _index = null;

    private async Task<RetrievalIndex> IndexAsync(CancellationToken ct)
    {
        if (_index is { } have) return have;
        await _indexGate.WaitAsync(ct);
        try
        {
            if (_index is { } again) return again;
            var (scope, db) = Open(); using (scope)
            {
                var rows = await (from c in db.VishAiChunks.AsNoTracking() join d in db.VishAiDocuments.AsNoTracking() on c.DocumentId equals d.Id
                                  select new { c.Id, c.DocumentId, d.Title, d.Url, c.Text }).ToListAsync(ct);
                return _index = new RetrievalIndex(rows.Select(r => new KnowledgeChunk(r.Id, r.DocumentId, r.Title, r.Url, r.Text)));
            }
        }
        finally { _indexGate.Release(); }
    }

    public async Task<VishAiDocument> LearnAsync(string kind, string title, string text, string? url, string? user, CancellationToken ct, long? replaceId = null)
    {
        text = (text ?? "").Trim();
        if (text.Length < 20) throw new InvalidOperationException("There is not enough text to learn from (at least a sentence or two).");
        if (text.Length > MaxDocumentChars) text = text[..MaxDocumentChars];
        title = string.IsNullOrWhiteSpace(title) ? "Untitled" : title.Trim()[..Math.Min(300, title.Trim().Length)];
        var pieces = Chunker.Split(text);
        var (scope, db) = Open(); using (scope)
        {
            VishAiDocument? doc = replaceId is { } rid ? await db.VishAiDocuments.FirstOrDefaultAsync(d => d.Id == rid, ct) : null;
            if (doc is null) { doc = new VishAiDocument { Kind = kind, CreatedBy = user }; db.VishAiDocuments.Add(doc); }
            else await db.VishAiChunks.Where(c => c.DocumentId == doc.Id).ExecuteDeleteAsync(ct);
            doc.Title = title; doc.Url = url; doc.Text = text; doc.ChunkCount = pieces.Count; doc.UpdatedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            db.VishAiChunks.AddRange(pieces.Select((p, i) => new VishAiChunk { DocumentId = doc.Id, Ordinal = i, Text = p }));
            await db.SaveChangesAsync(ct);
            InvalidateIndex();
            return doc;
        }
    }

    public async Task<VishAiDocument> LearnUrlAsync(string url, string? user, CancellationToken ct, long? replaceId = null)
    {
        var page = await _web.FetchAsync(url, ct);
        return await LearnAsync("url", page.Title, page.Text, page.Url, user, ct, replaceId);
    }

    public async Task<VishAiDocument?> RelearnAsync(long id, string? user, CancellationToken ct)
    {
        VishAiDocument? doc;
        var (scope, db) = Open(); using (scope) doc = await db.VishAiDocuments.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct);
        if (doc is null) return null;
        return doc.Kind == "url" && doc.Url is not null ? await LearnUrlAsync(doc.Url, user, ct, id) : await LearnAsync(doc.Kind, doc.Title, doc.Text, doc.Url, user, ct, id);
    }

    public async Task<bool> DeleteDocumentAsync(long id, CancellationToken ct)
    {
        var (scope, db) = Open(); using (scope)
        {
            await db.VishAiChunks.Where(c => c.DocumentId == id).ExecuteDeleteAsync(ct);
            var n = await db.VishAiDocuments.Where(d => d.Id == id).ExecuteDeleteAsync(ct);
            InvalidateIndex();
            return n > 0;
        }
    }

    public async Task<VishAiMemory> RememberAsync(string fact, string? user, CancellationToken ct)
    {
        fact = fact.Trim(); if (fact.Length < 4) throw new InvalidOperationException("Tell me a fact worth remembering.");
        var (scope, db) = Open(); using (scope)
        {
            var m = new VishAiMemory { Text = fact[..Math.Min(600, fact.Length)], CreatedBy = user };
            db.VishAiMemories.Add(m); await db.SaveChangesAsync(ct); return m;
        }
    }

    // ------------------------------------------------------------------ live context (read-only summaries)
    public string LiveContext()
    {
        var all = _fleet.All;
        if (all.Count == 0) return "No server has been polled yet.";
        var sb = new StringBuilder();
        sb.Append($"{all.Count} monitored servers: {all.Count(s => s.State == "ok")} healthy, {all.Count(s => s.State == "warn")} warning, {all.Count(s => s.State == "crit")} critical, {all.Count(s => s.State == "offline")} unreachable.\n");
        foreach (var s in all.Where(s => s.State != "ok").OrderByDescending(s => s.State == "offline" ? 4 : s.State == "crit" ? 3 : 2).Take(10))
            sb.Append($"- {s.Name} ({s.Platform}, group {s.Group}): {s.State}" + (s.State == "offline" ? " — " + ReportScheduler.Services.Guardrails.AiScrub.Sql(s.Error, 300) : s.Findings.Count > 0 ? " — " + string.Join("; ", s.Findings.OrderByDescending(f => f.Severity).Take(3).Select(f => f.Title)) : "") + "\n");
        var cpu = all.Where(s => s.Metrics.TryGetValue("cpu_pct", out var v) && v is not null).Select(s => (s.Name, Cpu: FleetCollector.D(s.Metrics["cpu_pct"]))).Where(x => x.Cpu is not null).OrderByDescending(x => x.Cpu).Take(3).ToList();
        if (cpu.Count > 0) sb.Append("Highest CPU: " + string.Join(", ", cpu.Select(x => $"{x.Name} {x.Cpu:0}%")) + "\n");
        return sb.ToString();
    }

    private string PageContext(PageInfo? p)
    {
        if (p is null) return "";
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(p.Title)) sb.Append("Page: ").Append(p.Title.Trim(), 0, Math.Min(120, p.Title.Trim().Length));
        if (!string.IsNullOrWhiteSpace(p.Path)) sb.Append(" (").Append(p.Path.Trim(), 0, Math.Min(160, p.Path.Trim().Length)).Append(')');
        if (!string.IsNullOrWhiteSpace(p.Heading)) sb.Append("\nHeading: ").Append(p.Heading.Trim(), 0, Math.Min(160, p.Heading.Trim().Length));
        if (p.ServerId is { } id && _fleet.Get(id) is { } s)
            sb.Append($"\nServer open: {s.Name} ({s.Platform}), state {s.State}" + (s.Findings.Count > 0 ? ", findings: " + string.Join("; ", s.Findings.Take(4).Select(f => f.Title)) : ""));
        // Guardrails: selected text can be data on the page: secrets and literal values are removed before it goes to the AI service.
        if (!string.IsNullOrWhiteSpace(p.Selection)) sb.Append("\nText the person selected: \"").Append(ReportScheduler.Services.Guardrails.AiScrub.Sql(p.Selection.Trim(), 1500)).Append('"');
        return sb.ToString();
    }

    // ------------------------------------------------------------------ chat
    public async Task<ChatOutcome> ChatAsync(string user, long? conversationId, string message, PageInfo? page, bool canTeach, CancellationToken ct)
    {
        message = (message ?? "").Trim();
        if (message.Length == 0) throw new InvalidOperationException("Type a question first.");
        if (message.Length > 6000) throw new InvalidOperationException("That message is too long (6000 characters at most).");
        var settings = await GetSettingsAsync(ct);
        if (!settings.Enabled) throw new InvalidOperationException($"{settings.Name} is switched off by an administrator.");

        var (scope, db) = Open(); using (scope)
        {
            VishAiConversation? conv = conversationId is { } cid ? await db.VishAiConversations.FirstOrDefaultAsync(c => c.Id == cid && c.UserName == user, ct) : null;
            if (conv is null) { conv = new VishAiConversation { UserName = user, Title = Engine.TitleFrom(message) }; db.VishAiConversations.Add(conv); await db.SaveChangesAsync(ct); }
            var history = await db.VishAiMessages.AsNoTracking().Where(m => m.ConversationId == conv.Id).OrderByDescending(m => m.Id).Take(Engine.MaxHistoryTurns).OrderBy(m => m.Id)
                .Select(m => new ChatTurn(m.Role, m.Content)).ToListAsync(ct);
            history = history.Select(t => t with { Content = ReportScheduler.Services.Guardrails.AiScrub.Secrets(t.Content) }).ToList();
            db.VishAiMessages.Add(new VishAiMessage { ConversationId = conv.Id, Role = "user", Content = message });

            // "Remember that ..." teaches a fact instead of asking the model
            if (Engine.TryParseRemember(message) is { } fact)
            {
                string reply; string kind = "remembered";
                if (!canTeach) { reply = "Only an administrator (or someone allowed to teach me) can add to my memory. Ask them to tell me this."; kind = "denied"; }
                else { await RememberAsync(fact, user, ct); reply = $"Got it. I will remember: **{fact}**"; }
                var rm = new VishAiMessage { ConversationId = conv.Id, Role = "assistant", Content = reply };
                db.VishAiMessages.Add(rm); conv.UpdatedUtc = DateTime.UtcNow; await db.SaveChangesAsync(ct);
                return new ChatOutcome(conv.Id, rm.Id, reply, Array.Empty<SourceRef>(), false, kind);
            }

            var memories = await db.VishAiMemories.AsNoTracking().OrderByDescending(m => m.Id).Take(60).Select(m => m.Text).ToListAsync(ct);
            var result = await Engine.AskAsync(_model, new AskRequest
            {
                Question = ReportScheduler.Services.Guardrails.AiScrub.Secrets(message), History = history, Knowledge = await IndexAsync(ct), Memories = memories, PageContext = PageContext(page), LiveContext = LiveContext(),
                Persona = new Persona { Name = settings.Name, Organisation = settings.Organisation, Instructions = settings.Instructions }, WebSearch = settings.WebSearch
            }, ct);

            var am = new VishAiMessage { ConversationId = conv.Id, Role = "assistant", Content = result.Answer, UsedWeb = result.UsedWeb, SourcesJson = result.Sources.Count > 0 ? JsonSerializer.Serialize(result.Sources, Json) : null };
            db.VishAiMessages.Add(am); conv.UpdatedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return new ChatOutcome(conv.Id, am.Id, result.Answer, result.Sources, result.UsedWeb, "answer");
        }
    }

    public static IReadOnlyList<SourceRef> ParseSources(string? json) =>
        string.IsNullOrEmpty(json) ? Array.Empty<SourceRef>() : JsonSerializer.Deserialize<List<SourceRef>>(json, Json) ?? new List<SourceRef>();
}
