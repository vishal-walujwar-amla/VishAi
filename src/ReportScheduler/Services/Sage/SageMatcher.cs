using System.Text;
using System.Text.RegularExpressions;

namespace ReportScheduler.Services.Sage;

/// <summary>One place a person can be taken to. <see cref="Keywords"/> are the words people actually say ("blocking", "slow queries", "kholo alerts").</summary>
public sealed record Dest(string Title, string Url, string Group, string Icon, string Description, string[] Keywords, string Kind = "page", int Boost = 0);

public sealed record SageMatch(string Title, string Url, string Group, string Icon, string Description, string Kind, int Score);

/// <summary>What Nexus says back. Intent: open (one clear answer: go there), choose (several plausible places), help, hello, thanks, who, none.</summary>
public sealed record SageReply(string Intent, string Reply, IReadOnlyList<SageMatch> Matches);

/// <summary>
/// Nexus 100+: the application guide. Turns what someone types ("blocking", "open alerts", "backup report", "kholo users", "slow queries on prod") into the right screen.
/// Pure and deterministic: no AI service, no key, instant, and unit-tested. Understands filler words in English and Hinglish, plurals, small typos and synonyms.
/// </summary>
public static class SageMatcher
{
    private static readonly HashSet<string> Filler = new(StringComparer.OrdinalIgnoreCase)
    {
        "open", "go", "goto", "to", "show", "me", "the", "a", "an", "please", "pls", "page", "screen", "tab", "menu", "take", "want", "need", "i", "my", "of", "for", "on", "in", "at", "and",
        "find", "where", "is", "are", "can", "you", "how", "do", "get", "thanks", "thank", "thx", "ok", "okay", "launch", "navigate", "jump", "bring", "up", "with", "kholo", "khol", "dikhao", "dikha", "jao", "chalo", "mujhe", "ka", "ki", "ke",
        "ko", "se", "me", "mein", "hai", "karo", "batao", "chahiye", "wala", "wali"
    };

    private static readonly Regex Greeting = new(@"^\s*(hi|hello|hey|hii+|namaste|namaskar|good\s+(morning|afternoon|evening)|yo|sup)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Thanks = new(@"\b(thanks|thank\s*you|thx|shukriya|dhanyavad|great|awesome|perfect)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Who = new(@"\b(who\s+are\s+you|what\s+are\s+you|your\s+name|tum\s+kaun|aap\s+kaun|kaun\s+ho)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Help = new(@"^\s*(help|\?|what\s+can\s+you\s+do|how\s+does\s+this\s+work|commands|madad|menu\s+list|index|everything)\s*\??\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string Normalize(string? s)
    {
        var sb = new StringBuilder();
        foreach (var c in (s ?? "").ToLowerInvariant()) sb.Append(char.IsLetterOrDigit(c) ? c : ' ');
        return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }

    public static string Stem(string w)
    {
        if (w.Length > 5 && w.EndsWith("ing", StringComparison.Ordinal)) return w[..^3];
        if (w.Length > 4 && w.EndsWith("ies", StringComparison.Ordinal)) return w[..^3] + "y";
        if (w.Length > 4 && w.EndsWith("es", StringComparison.Ordinal)) return w[..^2];
        if (w.Length > 3 && w.EndsWith('s') && !w.EndsWith("ss", StringComparison.Ordinal)) return w[..^1];
        return w;
    }

    public static List<string> Tokens(string? s, bool dropFiller)
    {
        var list = new List<string>();
        foreach (var w in Normalize(s).Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (!(dropFiller && Filler.Contains(w))) list.Add(Stem(w));
        return list;
    }

    /// <summary>Edit distance where swapping two neighbouring letters (backpus / backups) counts as one typo. Gives up early past <paramref name="max"/>.</summary>
    private static int Lev(string a, string b, int max)
    {
        if (Math.Abs(a.Length - b.Length) > max) return max + 1;
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
            }
        return d[a.Length, b.Length];
    }

    /// <summary>How well one query word matches a word of the destination: exact 1, prefix .85, one typo .7, in the description .35, none 0.</summary>
    private static double TokenScore(string q, HashSet<string> strong, HashSet<string> weak)
    {
        if (strong.Contains(q)) return 1.0;
        if (q.Length >= 3 && strong.Any(w => w.StartsWith(q, StringComparison.Ordinal) || (w.Length >= 4 && q.StartsWith(w, StringComparison.Ordinal) && q.Length - w.Length <= 2))) return 0.85;
        if (q.Length >= 3)
        {
            var max = q.Length >= 8 ? 2 : 1;
            // short words must at least start the same way (usr -> user), otherwise "job" would match half the dictionary
            if (strong.Any(w => w.Length >= 4 && Lev(q, w, max) <= max && (q.Length >= 5 || q[0] == w[0]))) return 0.7;
        }
        if (weak.Contains(q)) return 0.35;
        return 0;
    }

    public static int Score(Dest d, string query)
    {
        var qn = string.Join(' ', Tokens(query, dropFiller: true));
        if (qn.Length == 0) return 0;
        var title = string.Join(' ', Tokens(d.Title, false));
        double best = 0;

        if (qn == title) best = 100;
        else if (title.StartsWith(qn, StringComparison.Ordinal)) best = 84;
        else if (qn.Length >= 3 && (title.Contains(qn, StringComparison.Ordinal) || qn.Contains(title, StringComparison.Ordinal) && title.Length >= 4)) best = 74;

        foreach (var kw in d.Keywords)
        {
            var k = string.Join(' ', Tokens(kw, false)); if (k.Length == 0) continue;
            if (k == qn) best = Math.Max(best, 94);   // curated synonyms: saying one exactly is a clear request
            else if (qn.Length >= 4 && k.Contains(qn, StringComparison.Ordinal)) best = Math.Max(best, 72);
            else if (k.Length >= 4 && qn.Contains(k, StringComparison.Ordinal) && k.Length >= qn.Length * 0.6) best = Math.Max(best, 78);   // the query is mostly this keyword, not a longer request that merely contains it
        }

        var qt = Tokens(query, dropFiller: true);
        var strong = new HashSet<string>(Tokens(d.Title + " " + string.Join(' ', d.Keywords), false));
        var weak = new HashSet<string>(Tokens(d.Description + " " + d.Group, false));
        var perToken = qt.Select(t => TokenScore(t, strong, weak)).ToList();
        if (perToken.Count > 0 && perToken.All(s => s >= 0.6))
        {
            var titleSet = new HashSet<string>(Tokens(d.Title, false));
            var titleWords = titleSet.Count;
            var fromTitle = qt.All(t => TokenScore(t, titleSet, new HashSet<string>()) >= 0.6) ? 8 : 0;                // the words are in the NAME of the screen
            var longer = d.Kind == "page" ? Math.Min(15, 5 * Math.Max(0, titleWords - qt.Count)) : 0;   // per-server entries have long names by construction                                         // "roles" fits "Roles & permissions" better than "Users & roles"
            best = Math.Max(best, 38 + 45 * perToken.Average() + fromTitle - longer);                                  // every word was found
        }
        else if (perToken.Count > 1 && perToken.Count(s => s >= 0.6) >= 1)
            best = Math.Max(best, 18 + 28 * perToken.Average());                       // some words were found
        else if (perToken.Count == 1 && perToken[0] > 0)
            best = Math.Max(best, 24 * perToken[0]);

        return best <= 0 ? 0 : (int)Math.Min(100, best + d.Boost);
    }

    public static IReadOnlyList<SageMatch> Search(IEnumerable<Dest> dests, string query, int take = 6, int min = 30) =>
        dests.Select(d => (d, s: Score(d, query))).Where(x => x.s >= min).OrderByDescending(x => x.s).ThenBy(x => x.d.Title.Length)
            .GroupBy(x => x.d.Url).Select(g => g.First()).Take(take)                                                                // two names for one screen show once
            .Select(x => new SageMatch(x.d.Title, x.d.Url, x.d.Group, x.d.Icon, x.d.Description, x.d.Kind, x.s)).ToList();

    public static SageReply Ask(IReadOnlyList<Dest> dests, string? text, string persona = "Nexus")
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) return new SageReply("help", HelpText(persona), Array.Empty<SageMatch>());
        if (Help.IsMatch(text)) return new SageReply("help", HelpText(persona), Array.Empty<SageMatch>());
        if (Who.IsMatch(text) && text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 5)
            return new SageReply("who", $"I am **{persona}**, the guide to this whole application, built with 100+ years of combined DBA and operations experience. Tell me a screen, report, server or problem and I will take you straight there.", Array.Empty<SageMatch>());
        var found = Search(dests, text);
        // a greeting / thanks only counts when no screen was asked for ("alerts please thanks" still opens the alerts)
        if (found.Count == 0 || found[0].Score < 60)
        {
            if (Greeting.IsMatch(text)) return new SageReply("hello", $"Hello! {persona} here. Type where you want to go: a menu, a report, a server, or just what you are trying to do (for example **blocking**, **backup**, **create job**, **users**).", Array.Empty<SageMatch>());
            if (Thanks.IsMatch(text)) return new SageReply("thanks", "Happy to help. Anything else you want to open?", Array.Empty<SageMatch>());
        }
        if (found.Count == 0)
            return new SageReply("none", $"I could not find a screen for **“{Trim(text)}”**. Try a shorter word such as *alerts*, *backup*, *servers*, *jobs* or *users*, or press **Browse everything**. For a how-to question you can ask VishAI.", Array.Empty<SageMatch>());
        var top = found[0]; var second = found.Count > 1 ? found[1].Score : 0;
        if ((top.Score >= 85 && top.Score - second >= 8) || (top.Score >= 78 && top.Score - second >= 14) || (top.Score >= 70 && top.Score - second >= 25)) return new SageReply("open", $"Opening **{top.Title}**…", new[] { top });
        return new SageReply("choose", found.Count == 1 || top.Score - second >= 4 ? $"Did you mean **{top.Title}**?" + (found.Count > 1 ? " Or one of these:" : "") : "I found a few places that fit. Which one?", found);
    }

    private static string Trim(string s) => s.Length <= 40 ? s : s[..37] + "…";

    public static string HelpText(string persona) =>
        $"I am **{persona}**. Type any menu, report, server or keyword and I open the screen. Examples:\n- **alerts**, **users**, **backups**, **sql jobs**\n- **blocking**, **slow queries**, **disk space**, **deadlocks**\n- a report or server name\n- **create job**, **add server**, **change password**, **mobile app**\nPress **Browse everything** for the full index, or **Ctrl+K** from any page.";
}
