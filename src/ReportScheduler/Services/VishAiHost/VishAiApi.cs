using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Monitoring.Ai;
using ReportScheduler.Services.Users;
using VishAi.Brain;

namespace ReportScheduler.Services.VishAiHost;

public sealed record ChatBody(long? ConversationId, string? Message, PageInfo? Page);
public sealed record FeedbackBody(long MessageId, int Rating);
public sealed record NoteBody(string? Title, string? Text);
public sealed record UrlBody(string? Url);
public sealed record MemoryBody(string? Text);
public sealed record VishAiSettingsBody(bool Enabled, string? Name, string? Organisation, string? Instructions, bool WebSearch);

/// <summary>Endpoints behind the VishAI chat (the widget on every page, the VishAI page and the mobile app). Same sign-in and CSRF rules as the other APIs.</summary>
public static class VishAiApi
{
    private static bool CanTeach(HttpContext c) => c.User.IsInRole(Roles.Admin) || Permissions.Split(c.User.FindFirst("perm")?.Value).Contains("vishai.teach");
    private static string Me(HttpContext c) => c.User.Identity?.Name ?? "unknown";

    public static void MapVishAiApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/vishai").RequireAuthorization();
        // a change to the knowledge or memory shows in /status at once (its counts are cached a minute)
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var result = await next(ctx);
            if (!HttpMethods.IsGet(ctx.HttpContext.Request.Method) && !ctx.HttpContext.Request.Path.StartsWithSegments("/api/vishai/chat"))
                ctx.HttpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>().Remove("vishai:status-counts");
            return result;
        });
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var req = ctx.HttpContext.Request;
            if (!HttpMethods.IsGet(req.Method) && !req.Headers.ContainsKey(MonitorApi.CsrfHeader)) return Results.BadRequest(new { error = "Missing request header." });
            return await next(ctx);
        });

        api.MapGet("/status", async (HttpContext http, VishAiService svc, AiConfig ai, AppDbContext db, Microsoft.Extensions.Caching.Memory.IMemoryCache cache, CancellationToken ct) =>
        {
            var s = await svc.GetSettingsAsync(ct);
            var aiCfg = await ai.GetAsync(ct);
            var key = aiCfg.ApiKey;
            // every page asks for this (the assistant widget): the three counts are kept a minute instead of counting the tables each time
            var counts = await Microsoft.Extensions.Caching.Memory.CacheExtensions.GetOrCreateAsync(cache, "vishai:status-counts", async e =>
            {
                e.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(60);
                return (Docs: await db.VishAiDocuments.CountAsync(ct), Mems: await db.VishAiMemories.CountAsync(ct), Chunks: await db.VishAiChunks.CountAsync(ct));
            });
            return Results.Ok(new
            {
                s.Enabled, s.Name, s.Organisation, s.WebSearch, configured = !string.IsNullOrWhiteSpace(key), canTeach = CanTeach(http),
                ai = aiCfg.ProviderLabel + " · " + aiCfg.Model, provider = aiCfg.Provider,
                documents = counts.Docs, memories = counts.Mems, chunks = counts.Chunks
            });
        });

        api.MapPost("/chat", async (HttpContext http, ChatBody b, VishAiService svc, CancellationToken ct) =>
        {
            try
            {
                var r = await svc.ChatAsync(Me(http), b.ConversationId, b.Message ?? "", b.Page, CanTeach(http), ct);
                return Results.Ok(new { conversationId = r.ConversationId, messageId = r.MessageId, answer = r.Answer, sources = r.Sources, usedWeb = r.UsedWeb, kind = r.Kind });
            }
            catch (Exception ex) when (ex is InvalidOperationException or ClaudeApiException or ArgumentException) { return Results.BadRequest(new { error = ex.Message }); }
        });

        api.MapGet("/conversations", async (HttpContext http, AppDbContext db, CancellationToken ct) =>
        {
            var me = Me(http);
            return Results.Ok(await db.VishAiConversations.AsNoTracking().Where(c => c.UserName == me).OrderByDescending(c => c.UpdatedUtc).Take(40).Select(c => new { c.Id, c.Title, c.UpdatedUtc }).ToListAsync(ct));
        });

        api.MapGet("/conversations/{id:long}", async (long id, HttpContext http, AppDbContext db, CancellationToken ct) =>
        {
            var me = Me(http);
            if (!await db.VishAiConversations.AnyAsync(c => c.Id == id && c.UserName == me, ct)) return Results.NotFound(new { error = "Conversation not found." });
            var rows = await db.VishAiMessages.AsNoTracking().Where(m => m.ConversationId == id).OrderBy(m => m.Id).ToListAsync(ct);
            return Results.Ok(rows.Select(m => new { m.Id, m.Role, m.Content, m.UsedWeb, m.Rating, sources = VishAiService.ParseSources(m.SourcesJson), m.CreatedUtc }));
        });

        api.MapDelete("/conversations/{id:long}", async (long id, HttpContext http, AppDbContext db, CancellationToken ct) =>
        {
            var me = Me(http);
            var c = await db.VishAiConversations.FirstOrDefaultAsync(x => x.Id == id && x.UserName == me, ct);
            if (c is null) return Results.NotFound(new { error = "Conversation not found." });
            await db.VishAiMessages.Where(m => m.ConversationId == id).ExecuteDeleteAsync(ct);
            db.VishAiConversations.Remove(c); await db.SaveChangesAsync(ct);
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/feedback", async (HttpContext http, FeedbackBody b, AppDbContext db, CancellationToken ct) =>
        {
            var me = Me(http);
            var m = await (from msg in db.VishAiMessages join c in db.VishAiConversations on msg.ConversationId equals c.Id where msg.Id == b.MessageId && c.UserName == me select msg).FirstOrDefaultAsync(ct);
            if (m is null || m.Role != "assistant") return Results.NotFound(new { error = "Message not found." });
            m.Rating = b.Rating > 0 ? 1 : b.Rating < 0 ? -1 : null; await db.SaveChangesAsync(ct);
            return Results.Ok(new { ok = true });
        });

        // ---- teaching: administrators (or roles with "Teach VishAI")
        IResult Denied() => Results.Json(new { error = "Only an administrator (or a role allowed to teach VishAI) can change what it knows." }, statusCode: 403);

        api.MapGet("/knowledge", async (HttpContext http, AppDbContext db, CancellationToken ct) =>
            CanTeach(http) ? Results.Ok(await db.VishAiDocuments.AsNoTracking().OrderByDescending(d => d.UpdatedUtc).Select(d => new { d.Id, d.Title, d.Kind, d.Url, d.ChunkCount, chars = d.Text.Length, d.CreatedBy, d.CreatedUtc, d.UpdatedUtc }).ToListAsync(ct)) : Denied());

        api.MapGet("/knowledge/{id:long}", async (long id, HttpContext http, AppDbContext db, CancellationToken ct) =>
        {
            if (!CanTeach(http)) return Denied();
            var d = await db.VishAiDocuments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            return d is null ? Results.NotFound(new { error = "Not found." }) : Results.Ok(new { d.Id, d.Title, d.Kind, d.Url, text = d.Text.Length > 20000 ? d.Text[..20000] + "…" : d.Text });
        });

        api.MapPost("/knowledge/note", async (HttpContext http, NoteBody b, VishAiService svc, CancellationToken ct) =>
        {
            if (!CanTeach(http)) return Denied();
            try { var d = await svc.LearnAsync("note", b.Title ?? "", b.Text ?? "", null, Me(http), ct); return Results.Ok(new { d.Id, d.ChunkCount }); }
            catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        api.MapPost("/knowledge/url", async (HttpContext http, UrlBody b, VishAiService svc, CancellationToken ct) =>
        {
            if (!CanTeach(http)) return Denied();
            try { var d = await svc.LearnUrlAsync(b.Url ?? "", Me(http), ct); return Results.Ok(new { d.Id, d.Title, d.ChunkCount }); }
            catch (Exception ex) when (ex is WebLearningException or InvalidOperationException) { return Results.BadRequest(new { error = ex.Message }); }
        });

        api.MapPost("/knowledge/{id:long}/relearn", async (long id, HttpContext http, VishAiService svc, CancellationToken ct) =>
        {
            if (!CanTeach(http)) return Denied();
            try { var d = await svc.RelearnAsync(id, Me(http), ct); return d is null ? Results.NotFound(new { error = "Not found." }) : Results.Ok(new { d.Id, d.ChunkCount }); }
            catch (Exception ex) when (ex is WebLearningException or InvalidOperationException) { return Results.BadRequest(new { error = ex.Message }); }
        });

        api.MapDelete("/knowledge/{id:long}", async (long id, HttpContext http, VishAiService svc, CancellationToken ct) =>
            !CanTeach(http) ? Denied() : await svc.DeleteDocumentAsync(id, ct) ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "Not found." }));

        // teach it a good answer: the answer (with the question that led to it) becomes a knowledge note
        api.MapPost("/messages/{id:long}/teach", async (long id, HttpContext http, AppDbContext db, VishAiService svc, CancellationToken ct) =>
        {
            if (!CanTeach(http)) return Denied();
            var a = await db.VishAiMessages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id && m.Role == "assistant", ct);
            if (a is null) return Results.NotFound(new { error = "Message not found." });
            var q = await db.VishAiMessages.AsNoTracking().Where(m => m.ConversationId == a.ConversationId && m.Id < a.Id && m.Role == "user").OrderByDescending(m => m.Id).FirstOrDefaultAsync(ct);
            var d = await svc.LearnAsync("answer", "Q&A: " + Engine.TitleFrom(q?.Content ?? "Answer"), $"Question: {q?.Content}\n\nApproved answer:\n{a.Content}", null, Me(http), ct);
            return Results.Ok(new { d.Id });
        });

        api.MapGet("/memory", async (HttpContext http, AppDbContext db, CancellationToken ct) =>
            CanTeach(http) ? Results.Ok(await db.VishAiMemories.AsNoTracking().OrderByDescending(m => m.Id).Take(200).ToListAsync(ct)) : Denied());
        api.MapPost("/memory", async (HttpContext http, MemoryBody b, VishAiService svc, CancellationToken ct) =>
        {
            if (!CanTeach(http)) return Denied();
            try { return Results.Ok(await svc.RememberAsync(b.Text ?? "", Me(http), ct)); } catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });
        api.MapDelete("/memory/{id:long}", async (long id, HttpContext http, AppDbContext db, CancellationToken ct) =>
            !CanTeach(http) ? Denied() : Results.Ok(new { deleted = await db.VishAiMemories.Where(m => m.Id == id).ExecuteDeleteAsync(ct) }));

        api.MapGet("/settings", async (HttpContext http, VishAiService svc, CancellationToken ct) =>
        {
            if (!CanTeach(http)) return Denied();
            var s = await svc.GetSettingsAsync(ct);
            return Results.Ok(new { s.Enabled, s.Name, s.Organisation, s.Instructions, s.WebSearch });
        });
        api.MapPost("/settings", async (HttpContext http, VishAiSettingsBody b, VishAiService svc, CancellationToken ct) =>
        {
            if (!CanTeach(http)) return Denied();
            // Guardrails: only an administrator can switch web search on (it sends the question to a search engine through the AI service).
            var webSearch = b.WebSearch && (http.User.IsInRole("Admin") || (await svc.GetSettingsAsync(ct)).WebSearch);
            if (b.WebSearch && !webSearch) return Results.Json(new { error = "Only an administrator can switch web search on." }, statusCode: StatusCodes.Status403Forbidden);
            await svc.SaveSettingsAsync(new VishAiSettings { Enabled = b.Enabled, Name = b.Name ?? "", Organisation = b.Organisation ?? "", Instructions = b.Instructions, WebSearch = webSearch }, ct);
            return Results.Ok(new { ok = true });
        });
    }
}
