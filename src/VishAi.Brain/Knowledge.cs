using System.Text;
using System.Text.RegularExpressions;

namespace VishAi.Brain;

/// <summary>One searchable piece of the organisation's knowledge (a paragraph-sized slice of a document).</summary>
public sealed record KnowledgeChunk(long Id, long DocumentId, string DocumentTitle, string? Source, string Text);

/// <summary>Cuts text into overlapping, paragraph-aware chunks small enough to quote and big enough to make sense.</summary>
public static class Chunker
{
    public const int TargetChars = 900;
    public const int MaxChars = 1400;
    public const int OverlapChars = 120;

    public static List<string> Split(string? text)
    {
        var chunks = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return chunks;
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var paragraphs = Regex.Split(text, @"\n\s*\n").Select(p => Regex.Replace(p, @"[ \t]+", " ").Trim()).Where(p => p.Length > 0);
        var cur = new StringBuilder();
        void Flush()
        {
            var t = cur.ToString().Trim();
            if (t.Length > 0) chunks.Add(t);
            cur.Clear();
            if (t.Length > OverlapChars) cur.Append(t[^OverlapChars..].Substring(t[^OverlapChars..].IndexOf(' ') + 1)).Append(' ');   // start the next chunk mid-thought, on a word boundary
        }
        foreach (var para in paragraphs)
        {
            var p = para;
            while (p.Length > MaxChars)                                   // a very long paragraph: cut at a sentence or word end
            {
                var cut = p.LastIndexOfAny(new[] { '.', '!', '?', '\n' }, MaxChars - 1, MaxChars / 2);
                if (cut < 0) cut = p.LastIndexOf(' ', MaxChars - 1);
                if (cut <= 0) cut = MaxChars - 1;
                if (cur.Length + cut > MaxChars) Flush();
                cur.Append(p, 0, cut + 1).Append(' '); p = p[(cut + 1)..].TrimStart();
                Flush();
            }
            if (cur.Length > 0 && cur.Length + p.Length > TargetChars) Flush();
            cur.Append(p).Append("\n\n");
        }
        var last = cur.ToString().Trim();
        if (last.Length > 0 && (chunks.Count == 0 || !chunks[^1].EndsWith(last, StringComparison.Ordinal))) chunks.Add(last);
        return chunks;
    }
}

/// <summary>A scored search hit.</summary>
public sealed record Hit(KnowledgeChunk Chunk, double Score);

/// <summary>
/// In-memory BM25 index over the knowledge chunks. An organisation's own notes and pages are thousands of chunks, not millions, so this is instant
/// and needs no external search service. Rebuild it when the knowledge changes.
/// </summary>
public sealed class RetrievalIndex
{
    private static readonly HashSet<string> Stop = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "and", "or", "of", "to", "in", "on", "for", "is", "are", "was", "were", "be", "it", "this", "that", "with", "as", "at", "by", "from", "how", "what", "why", "when",
        "which", "who", "do", "does", "can", "i", "we", "you", "my", "our", "me", "about", "please", "tell", "show", "give", "kya", "hai", "ka", "ki", "ko", "se", "me", "mein"
    };

    private readonly List<(KnowledgeChunk Chunk, Dictionary<string, int> Tf, int Len)> _docs = new();
    private readonly Dictionary<string, int> _df = new();
    private readonly double _avgLen;

    public int Count => _docs.Count;

    public RetrievalIndex(IEnumerable<KnowledgeChunk> chunks)
    {
        foreach (var c in chunks)
        {
            var tokens = Tokenize(c.DocumentTitle + " " + c.Text);
            var tf = new Dictionary<string, int>();
            foreach (var t in tokens) tf[t] = tf.GetValueOrDefault(t) + 1;
            foreach (var t in tf.Keys) _df[t] = _df.GetValueOrDefault(t) + 1;
            _docs.Add((c, tf, tokens.Count));
        }
        _avgLen = _docs.Count == 0 ? 1 : Math.Max(1, _docs.Average(d => d.Len));
    }

    public static List<string> Tokenize(string? text)
    {
        var list = new List<string>();
        foreach (Match m in Regex.Matches((text ?? "").ToLowerInvariant(), @"[\p{L}\p{N}][\p{L}\p{N}_\-.]*"))
        {
            var w = m.Value.TrimEnd('.', '-');
            if (w.Length < 2 || Stop.Contains(w)) continue;
            list.Add(Stem(w));
        }
        return list;
    }

    private static string Stem(string w)
    {
        if (w.Length > 5 && w.EndsWith("ing", StringComparison.Ordinal)) return w[..^3];
        if (w.Length > 4 && w.EndsWith("es", StringComparison.Ordinal)) return w[..^2];
        if (w.Length > 4 && w.EndsWith("ed", StringComparison.Ordinal)) return w[..^2];
        if (w.Length > 3 && w.EndsWith('s') && !w.EndsWith("ss", StringComparison.Ordinal)) return w[..^1];
        return w;
    }

    public List<Hit> Search(string? query, int k = 5, double minScore = 0.2)
    {
        var q = Tokenize(query).Distinct().ToList();
        if (q.Count == 0 || _docs.Count == 0) return new List<Hit>();
        const double k1 = 1.4, b = 0.75;
        var n = _docs.Count;
        var hits = new List<Hit>();
        foreach (var (chunk, tf, len) in _docs)
        {
            double score = 0;
            foreach (var term in q)
            {
                if (!tf.TryGetValue(term, out var f)) continue;
                var df = _df[term];
                var idf = Math.Max(0.2, Math.Log(1 + (n - df + 0.5) / (df + 0.5)));   // a floor: in a small knowledge base a word every page uses still counts a little
                score += idf * (f * (k1 + 1)) / (f + k1 * (1 - b + b * len / _avgLen));
            }
            if (score >= minScore) hits.Add(new Hit(chunk, score));
        }
        // at most two chunks of one document, so one long page cannot crowd out everything else
        return hits.OrderByDescending(h => h.Score).GroupBy(h => h.Chunk.DocumentId).SelectMany(g => g.Take(2)).OrderByDescending(h => h.Score).Take(k).ToList();
    }
}
