using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AppleMusicLyrics.Models;

namespace AppleMusicLyrics.Services;

public static partial class TtmlParser
{
    private static readonly XNamespace NsTtml = "http://www.w3.org/ns/ttml";
    private static readonly XNamespace NsTtm = "http://www.w3.org/ns/ttml#metadata";
    private static readonly XNamespace NsItunes = "http://music.apple.com/lyric-ttml-internal";
    private static readonly XNamespace NsXml = XNamespace.Xml;

    public static LyricDocumentDto Parse(string ttmlXml, string source, string? catalogId = null)
    {
        var doc = new LyricDocumentDto
        {
            PrimarySource = source,
            CatalogId = catalogId
        };

        if (string.IsNullOrWhiteSpace(ttmlXml))
            return doc;

        XDocument xml;
        try
        {
            xml = XDocument.Parse(ttmlXml, LoadOptions.PreserveWhitespace);
        }
        catch
        {
            return doc;
        }

        var root = xml.Root;
        if (root is null) return doc;

        doc.Language = root.Attribute(NsXml + "lang")?.Value ?? root.Attribute("lang")?.Value;
        var timingAttr = root.Attribute(NsItunes + "timing")?.Value ?? string.Empty;
        bool isWordTiming = timingAttr.Equals("Word", StringComparison.OrdinalIgnoreCase);

        // 1. Extract Apple Music <iTunesMetadata> keyed translations & transliterations (for="L1"...)
        var keyedTranslations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var keyedRomaji = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var itunesMeta = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "iTunesMetadata");
        if (itunesMeta is not null)
        {
            // Translations: prefer Simplified Chinese -> Traditional Chinese -> any zh -> first available
            var translationNodes = itunesMeta.Descendants().Where(e => e.Name.LocalName == "translation").ToList();
            var chosenTrans = ChoosePreferredTranslation(translationNodes);
            if (chosenTrans is not null)
            {
                foreach (var textEl in chosenTrans.Elements().Where(e => e.Name.LocalName == "text"))
                {
                    var key = textEl.Attribute("for")?.Value;
                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        var val = ExtractCleanText(textEl);
                        if (!string.IsNullOrWhiteSpace(val))
                            keyedTranslations[key] = val;
                    }
                }
            }

            // Transliterations (Romaji / Pinyin / etc.)
            var translitNodes = itunesMeta.Descendants().Where(e => e.Name.LocalName == "transliteration").ToList();
            var chosenTranslit = ChoosePreferredTransliteration(translitNodes);
            if (chosenTranslit is not null)
            {
                foreach (var textEl in chosenTranslit.Elements().Where(e => e.Name.LocalName == "text"))
                {
                    var key = textEl.Attribute("for")?.Value;
                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        var val = ExtractCleanText(textEl);
                        if (!string.IsNullOrWhiteSpace(val))
                            keyedRomaji[key] = val;
                    }
                }
            }
        }

        // 1b. Detect primary vocal agent (first <ttm:agent xml:id="..."/> or default "v1")
        //     Any other agent (e.g. v2, v3, v1000, v2000, other) is treated as secondary/duet vocal.
        string primaryAgent = root.Descendants()
            .Where(e => e.Name.LocalName == "agent")
            .Select(e => e.Attribute(NsXml + "id")?.Value ?? e.Attribute("id")?.Value)
            .FirstOrDefault(id => !string.IsNullOrWhiteSpace(id)) ?? "v1";

        // 2. Parse <body> -> <p> lines
        var body = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "body");
        if (body is null) return doc;

        var lines = new List<LyricLineDto>();
        int autoKey = 1;

        foreach (var p in body.Descendants().Where(e => e.Name.LocalName == "p"))
        {
            double startMs = ParseTimestamp(p.Attribute("begin")?.Value);
            double endMs = ParseTimestamp(p.Attribute("end")?.Value);
            if (double.IsNaN(startMs)) continue;

            string key = p.Attribute(NsItunes + "key")?.Value ?? $"L{autoKey}";
            autoKey++;

            string agent = p.Attribute(NsTtm + "agent")?.Value ?? p.Attribute("agent")?.Value ?? string.Empty;
            bool isDuet = !string.IsNullOrWhiteSpace(agent)
                && !agent.Equals(primaryAgent, StringComparison.OrdinalIgnoreCase);

            var line = ParseParagraph(p, key, startMs, endMs, isDuet, isBg: false, out var bgLines);

            // Attach keyed iTunesMetadata translation & romaji if inline didn't already supply them
            if (string.IsNullOrWhiteSpace(line.TranslatedLyric) && keyedTranslations.TryGetValue(key, out var kt))
                line.TranslatedLyric = kt;
            if (string.IsNullOrWhiteSpace(line.RomanLyric) && keyedRomaji.TryGetValue(key, out var kr))
                line.RomanLyric = kr;

            if (!string.IsNullOrWhiteSpace(line.Original))
            {
                lines.Add(line);
                if (bgLines.Count > 0)
                    lines.AddRange(bgLines);
            }
        }

        // Fill missing EndTime ONLY from own words or next NON-BG main line's StartTime
        // (v1.2 Fix 2.3.1: NEVER let an embedded x-bg sub-lyric's begin truncate its parent main line's end!)
        for (int i = 0; i < lines.Count; i++)
        {
            var ln = lines[i];
            if (ln.Words.Count > 0)
            {
                double lastWordEnd = ln.Words.Max(w => w.EndTime);
                if (double.IsNaN(ln.EndTime) || ln.EndTime < lastWordEnd)
                    ln.EndTime = lastWordEnd;
            }
            if (double.IsNaN(ln.EndTime) || ln.EndTime <= ln.StartTime)
            {
                var nextNonBg = lines.Skip(i + 1).FirstOrDefault(x => !x.IsBG && x.StartTime > ln.StartTime);
                if (nextNonBg is not null)
                    ln.EndTime = nextNonBg.StartTime;
                else
                    ln.EndTime = ln.StartTime + 4000;
            }
            if (ln.Words.Count == 0)
            {
                ln.Words.Add(new LyricWord
                {
                    StartTime = ln.StartTime,
                    EndTime = ln.EndTime,
                    Word = ln.Original
                });
            }
        }

        doc.Lines = lines;
        doc.HasWordTiming = isWordTiming || lines.Any(l => l.Words.Count > 1);
        doc.HasTranslation = lines.Any(l => !string.IsNullOrWhiteSpace(l.TranslatedLyric));
        doc.HasRomaji = lines.Any(l => !string.IsNullOrWhiteSpace(l.RomanLyric));
        if (doc.HasTranslation) doc.TranslationSource = source;
        if (doc.HasRomaji) doc.RomajiSource = source;
        doc.NeedsRomajiFallback = !doc.HasRomaji && ContainsJapanese(lines);

        return doc;
    }

    private static LyricLineDto ParseParagraph(
        XElement p,
        string key,
        double startMs,
        double endMs,
        bool isDuet,
        bool isBg,
        out List<LyricLineDto> bgLines)
    {
        bgLines = new List<LyricLineDto>();
        var line = new LyricLineDto
        {
            Key = key,
            StartTime = startMs,
            EndTime = endMs,
            IsDuet = isDuet,
            IsBG = isBg
        };

        var originalBuilder = new StringBuilder();
        var words = new List<LyricWord>();

        foreach (var node in p.Nodes())
        {
            if (node is XText textNode)
            {
                var txt = textNode.Value;
                if (string.IsNullOrEmpty(txt)) continue;

                // Preserve single inter-word spaces between timed spans
                if (words.Count > 0 && string.IsNullOrWhiteSpace(txt))
                {
                    if (!words[^1].Word.EndsWith(' '))
                    {
                        words[^1].Word += " ";
                        originalBuilder.Append(' ');
                    }
                }
                else if (!string.IsNullOrWhiteSpace(txt))
                {
                    var cleaned = CollapseWhitespace(txt);
                    originalBuilder.Append(cleaned);
                }
            }
            else if (node is XElement el && el.Name.LocalName == "span")
            {
                var role = el.Attribute(NsTtm + "role")?.Value ?? el.Attribute("role")?.Value ?? string.Empty;

                if (role.Equals("x-translation", StringComparison.OrdinalIgnoreCase))
                {
                    var trans = ExtractCleanText(el);
                    if (!string.IsNullOrWhiteSpace(trans))
                        line.TranslatedLyric = trans;
                    continue;
                }

                if (role.Equals("x-roman", StringComparison.OrdinalIgnoreCase))
                {
                    var roman = ExtractCleanText(el);
                    if (!string.IsNullOrWhiteSpace(roman))
                        line.RomanLyric = roman;
                    continue;
                }

                if (role.Equals("x-bg", StringComparison.OrdinalIgnoreCase))
                {
                    double bgStart = ParseTimestamp(el.Attribute("begin")?.Value);
                    double bgEnd = ParseTimestamp(el.Attribute("end")?.Value);
                    var bgLine = ParseParagraph(
                        el,
                        key + "_bg",
                        double.IsNaN(bgStart) ? startMs : bgStart,
                        double.IsNaN(bgEnd) ? endMs : bgEnd,
                        isDuet,
                        isBg: true,
                        out _
                    );
                    if (!string.IsNullOrWhiteSpace(bgLine.Original))
                        bgLines.Add(bgLine);
                    continue;
                }

                // Timed word/syllable span
                double wStart = ParseTimestamp(el.Attribute("begin")?.Value);
                double wEnd = ParseTimestamp(el.Attribute("end")?.Value);
                string wText = el.Value;
                if (string.IsNullOrEmpty(wText)) continue;

                originalBuilder.Append(wText);
                if (!double.IsNaN(wStart))
                {
                    words.Add(new LyricWord
                    {
                        StartTime = wStart,
                        EndTime = double.IsNaN(wEnd) ? wStart + 250 : Math.Max(wStart, wEnd),
                        Word = wText
                    });
                }
            }
        }

        line.Original = originalBuilder.ToString().Trim();
        if (words.Count > 0)
        {
            // Trim trailing spaces on last word only
            words[^1].Word = words[^1].Word.TrimEnd();
            line.Words = words;
            if (double.IsNaN(line.StartTime) || line.StartTime <= 0)
                line.StartTime = words[0].StartTime;
            if (double.IsNaN(line.EndTime) || line.EndTime <= line.StartTime)
                line.EndTime = words[^1].EndTime;
        }

        return line;
    }

    private static XElement? ChoosePreferredTranslation(List<XElement> nodes)
    {
        if (nodes.Count == 0) return null;
        string[] priorities = ["zh-Hans", "zh-CN", "zh-SG", "zh-Hant", "zh-TW", "zh-HK", "zh"];
        foreach (var pref in priorities)
        {
            var found = nodes.FirstOrDefault(n =>
                (n.Attribute(NsXml + "lang")?.Value ?? n.Attribute("lang")?.Value ?? string.Empty)
                .StartsWith(pref, StringComparison.OrdinalIgnoreCase));
            if (found is not null) return found;
        }
        return nodes[0];
    }

    private static XElement? ChoosePreferredTransliteration(List<XElement> nodes)
    {
        if (nodes.Count == 0) return null;
        var latn = nodes.FirstOrDefault(n =>
            (n.Attribute(NsXml + "lang")?.Value ?? n.Attribute("lang")?.Value ?? string.Empty)
            .Contains("Latn", StringComparison.OrdinalIgnoreCase));
        return latn ?? nodes[0];
    }

    private static string ExtractCleanText(XElement el)
    {
        // Concatenate inner text while respecting spacing between child spans
        var sb = new StringBuilder();
        foreach (var node in el.Nodes())
        {
            if (node is XText t) sb.Append(t.Value);
            else if (node is XElement child) sb.Append(child.Value);
        }
        return CollapseWhitespace(sb.ToString()).Trim();
    }

    private static string CollapseWhitespace(string input)
        => WhitespaceRegex().Replace(input, " ");

    public static double ParseTimestamp(string? ts)
    {
        if (string.IsNullOrWhiteSpace(ts)) return double.NaN;
        ts = ts.Trim();

        if (ts.EndsWith("ms", StringComparison.OrdinalIgnoreCase))
        {
            return double.TryParse(ts[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) ? ms : double.NaN;
        }
        if (ts.EndsWith("s", StringComparison.OrdinalIgnoreCase))
        {
            return double.TryParse(ts[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var sec) ? sec * 1000.0 : double.NaN;
        }

        var parts = ts.Split(':');
        try
        {
            if (parts.Length == 3)
            {
                double h = double.Parse(parts[0], CultureInfo.InvariantCulture);
                double m = double.Parse(parts[1], CultureInfo.InvariantCulture);
                double s = double.Parse(parts[2], CultureInfo.InvariantCulture);
                return (h * 3600 + m * 60 + s) * 1000.0;
            }
            if (parts.Length == 2)
            {
                double m = double.Parse(parts[0], CultureInfo.InvariantCulture);
                double s = double.Parse(parts[1], CultureInfo.InvariantCulture);
                return (m * 60 + s) * 1000.0;
            }
            if (parts.Length == 1)
            {
                return double.Parse(parts[0], CultureInfo.InvariantCulture) * 1000.0;
            }
        }
        catch { }

        return double.NaN;
    }

    public static bool ContainsJapanese(IEnumerable<LyricLineDto> lines)
    {
        int kanaCount = 0;
        foreach (var l in lines)
        {
            foreach (char c in l.Original)
            {
                if ((c >= '\u3040' && c <= '\u309F') || (c >= '\u30A0' && c <= '\u30FF'))
                {
                    kanaCount++;
                    if (kanaCount >= 3) return true;
                }
            }
        }
        return false;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
