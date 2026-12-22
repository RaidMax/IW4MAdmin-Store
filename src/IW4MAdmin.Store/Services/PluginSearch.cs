using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace IW4MAdmin.Store.Services;

/// <summary>
/// Forgiving search over the published plugins. Word endings, small typos and missing spaces don't matter, and only
/// half of the words have to match, so "ban evaders" and "discrod bot" find something. The best match comes first.
/// </summary>
public static partial class PluginSearch
{
    public const int MaxQueryLength = 100;

    private static readonly HashSet<string> Ignored =
        ["a", "an", "and", "for", "in", "of", "on", "or", "the", "to", "with", "my", "that", "plugin", "plugins", "iw4madmin"];

    public static List<CatalogEntry> Find(IEnumerable<CatalogEntry> plugins, string query)
    {
        var words = Words(query.Length > MaxQueryLength ? query[..MaxQueryLength] : query);
        var terms = words.Where(w => !Ignored.Contains(w)).DefaultIfEmpty(words.FirstOrDefault() ?? "")
            .Where(w => w.Length > 0).Distinct().ToList();

        return terms.Count == 0 ? [] : plugins
            .Select(p => (Plugin: p, Scores: Score(p, terms)))
            .Where(m => m.Scores.Count(s => s > 0) * 2 >= terms.Count && m.Scores.Any(s => s > 0))
            .OrderByDescending(m => m.Scores.Count(s => s > 0)).ThenByDescending(m => m.Scores.Sum())
            .ThenBy(m => m.Plugin.Name)
            .Select(m => m.Plugin).ToList();
    }

    /// <summary>How well each term matches. A hit in the name says more about a plugin than one in its description.</summary>
    private static List<double> Score(CatalogEntry plugin, List<string> terms)
    {
        (int Weight, List<string> Words)[] fields =
        [
            (10, Words(plugin.Name)), (8, Words(plugin.Tags)), (4, Words(plugin.Summary)),
            (3, Words($"{plugin.Author} {plugin.Publisher}")), (1, Words(plugin.Description))
        ];
        return terms.Select(term => fields.Max(f => f.Weight * Similarity(term, f.Words))).ToList();
    }

    private static double Similarity(string term, List<string> words)
    {
        var best = words.Select(w => Similarity(term, w)).DefaultIfEmpty(0).Max();

        // "votemanager" for "Vote Manager": try neighbouring words as one
        return best > 0 || term.Length < 5 ? best
            : words.Zip(words.Skip(1), (a, b) => a + b).Any(pair => pair.StartsWith(term)) ? 0.8 : 0;
    }

    private static double Similarity(string term, string word)
    {
        if (term == word)
        {
            return 1;
        }

        var (termStem, wordStem) = (Stem(term), Stem(word));
        if (termStem == wordStem)
        {
            return 0.95;
        }

        if (term.Length >= 2 && word.StartsWith(term))
        {
            return 0.9;
        }

        // "statistics" for "stats", and "blocker" inside "vpnblocker"
        if (wordStem.Length >= 4 && term.StartsWith(wordStem) || term.Length >= 4 && word.Contains(term))
        {
            return 0.7;
        }

        // people rarely get the first letter wrong, and requiring it keeps "note" from finding "vote"
        var allowed = term.Length switch { < 4 => 0, < 8 => 1, _ => 2 };
        return allowed > 0 && term[0] == word[0] && Math.Abs(term.Length - word.Length) <= allowed &&
               Distance(term, word) <= allowed ? 0.5 : 0;
    }

    /// <summary>Cuts common English endings, so "banning", "banned" and "bans" are all "ban".</summary>
    private static string Stem(string word)
    {
        foreach (var ending in new[] { "ing", "ers", "er", "ed", "es", "s", "e" })
        {
            if (word.Length - ending.Length >= 3 && word.EndsWith(ending))
            {
                word = word[..^ending.Length];
                return word.Length > 3 && word[^1] == word[^2] ? word[..^1] : word;
            }
        }

        return word;
    }

    /// <summary>Letters to add, drop, change or swap with their neighbour to get from one word to the other.</summary>
    private static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            for (var j = 1; j <= b.Length; j++)
            {
                var change = d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1);
                d[i, j] = Math.Min(change, Math.Min(d[i - 1, j], d[i, j - 1]) + 1);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                {
                    d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
                }
            }
        }

        return d[a.Length, b.Length];
    }

    private static List<string> Words(string text) =>
        WordPattern().Matches(Simplify(text)).Select(m => m.Value).ToList();

    /// <summary>Lowercase, without accents or apostrophes.</summary>
    public static string Simplify(string text) => string.Concat(text.Normalize(NormalizationForm.FormD)
        .Where(c => c is not ('\'' or '’') && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark))
        .ToLowerInvariant();

    [GeneratedRegex(@"[\p{L}\p{Nd}]+")]
    private static partial Regex WordPattern();
}
