using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AppleMusicLyrics.Models;

namespace AppleMusicLyrics.Services;

/// <summary>
/// v1.4 Apple Music Native Dual-Vocal TTML Parser:
///   - Extracts full ttm:agent vocal roles (v1, v2, v1000...) and embedded <span ttm:role="x-bg"> background vocals.
///   - Splits official <iTunesMetadata> <translations> and <transliterations> cleanly into main-line and
///     embedded x-bg sub-line tracks so background vocals receive their exact official phonetic/romanization & translation.
///   - Preserves outer parentheses/punctuation in XText nodes (e.g. "(霜露改 四季循 何时终)") inside timed Words so
///     syllable-level rendering never drops brackets or punctuation.
///   - Never allows an embedded x-bg start timestamp to truncate its parent main line's end timestamp.
/// </summary>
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

        // 1. Extract Apple Music <iTunesMetadata> keyed translations & transliterations (for="L1"...),
        //    separating main text from nested <span ttm:role="x-bg"> sub-vocal text!
        var keyedTranslations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var keyedBgTranslations = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var keyedRomaji = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var keyedBgRomaji = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        var itunesMeta = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "iTunesMetadata");
        if (itunesMeta is not null)
        {
            var translationNodes = itunesMeta.Descendants().Where(e => e.Name.LocalName == "translation").ToList();
            var chosenTrans = ChoosePreferredTranslation(translationNodes);
            if (chosenTrans is not null)
            {
                foreach (var textEl in chosenTrans.Elements().Where(e => e.Name.LocalName == "text"))
                {
                    var key = textEl.Attribute("for")?.Value;
                    if (string.IsNullOrWhiteSpace(key)) continue;

                    var (mainVal, bgVals) = ExtractMainAndBgTexts(textEl);
                    if (!string.IsNullOrWhiteSpace(mainVal))
                        keyedTranslations[key] = mainVal;
                    if (bgVals.Count > 0)
                        keyedBgTranslations[key] = bgVals;
                }
            }

            var translitNodes = itunesMeta.Descendants().Where(e => e.Name.LocalName == "transliteration").ToList();
            var chosenTranslit = ChoosePreferredTransliteration(translitNodes);
            if (chosenTranslit is not null)
            {
                foreach (var textEl in chosenTranslit.Elements().Where(e => e.Name.LocalName == "text"))
                {
                    var key = textEl.Attribute("for")?.Value;
                    if (string.IsNullOrWhiteSpace(key)) continue;

                    var (mainVal, bgVals) = ExtractMainAndBgTexts(textEl);
                    if (!string.IsNullOrWhiteSpace(mainVal))
                        keyedRomaji[key] = mainVal;
                    if (bgVals.Count > 0)
                        keyedBgRomaji[key] = bgVals;
                }
            }
        }

        // 1b. Detect primary vocal agent:
        //     Prefer first <ttm:agent type="person" xml:id="..."/> -> first <ttm:agent> -> first <p ttm:agent> -> "v1".
        var agentElements = root.Descendants().Where(e => e.Name.LocalName == "agent").ToList();
        string? primaryAgent = agentElements
            .Where(e => string.Equals(e.Attribute("type")?.Value, "person", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Attribute(NsXml + "id")?.Value ?? e.Attribute("id")?.Value)
            .FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));

        primaryAgent ??= agentElements
            .Select(e => e.Attribute(NsXml + "id")?.Value ?? e.Attribute("id")?.Value)
            .FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));

        // 2. Parse <body> -> <p> lines
        var body = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "body");
        if (body is null) return doc;

        var paragraphs = body.Descendants().Where(e => e.Name.LocalName == "p").ToList();
        primaryAgent ??= paragraphs
            .Select(p => p.Attribute(NsTtm + "agent")?.Value ?? p.Attribute("agent")?.Value)
            .FirstOrDefault(id => !string.IsNullOrWhiteSpace(id)) ?? "v1";

        var lines = new List<LyricLineDto>();
        int autoKey = 1;

        foreach (var p in paragraphs)
        {
            double startMs = ParseTimestamp(p.Attribute("begin")?.Value);
            double endMs = ParseTimestamp(p.Attribute("end")?.Value);
            if (double.IsNaN(startMs)) continue;

            string key = p.Attribute(NsItunes + "key")?.Value ?? $"L{autoKey}";
            autoKey++;

            string agent = (p.Attribute(NsTtm + "agent")?.Value ?? p.Attribute("agent")?.Value ?? string.Empty).Trim();
            bool isDuet = !string.IsNullOrWhiteSpace(agent)
                && !agent.Equals(primaryAgent, StringComparison.OrdinalIgnoreCase);

            var line = ParseParagraph(p, key, agent, startMs, endMs, isDuet, isBg: false, out var bgLines);

            // Attach keyed iTunesMetadata translation & romaji if inline didn't already supply them
            if (string.IsNullOrWhiteSpace(line.TranslatedLyric) && keyedTranslations.TryGetValue(key, out var kt))
                line.TranslatedLyric = kt;
            if (string.IsNullOrWhiteSpace(line.RomanLyric) && keyedRomaji.TryGetValue(key, out var kr))
                line.RomanLyric = kr;

            // Attach keyed x-bg sub-vocal translation & transliteration (matched by index inside <text for="key">)
            keyedBgTranslations.TryGetValue(key, out var bgTransList);
            keyedBgRomaji.TryGetValue(key, out var bgRomajiList);

            for (int bgIdx = 0; bgIdx < bgLines.Count; bgIdx++)
            {
                var bg = bgLines[bgIdx];
                if (string.IsNullOrWhiteSpace(bg.TranslatedLyric))
                {
                    if (bgTransList is not null && bgIdx < bgTransList.Count && !string.IsNullOrWhiteSpace(bgTransList[bgIdx]))
                        bg.TranslatedLyric = bgTransList[bgIdx];
                    else if (keyedTranslations.TryGetValue(bg.Key, out var bkt))
                        bg.TranslatedLyric = bkt;
                }
                if (string.IsNullOrWhiteSpace(bg.RomanLyric))
                {
                    if (bgRomajiList is not null && bgIdx < bgRomajiList.Count && !string.IsNullOrWhiteSpace(bgRomajiList[bgIdx]))
                        bg.RomanLyric = bgRomajiList[bgIdx];
                    else if (keyedRomaji.TryGetValue(bg.Key, out var bkr))
                        bg.RomanLyric = bkr;
                }
            }

            if (!string.IsNullOrWhiteSpace(line.Original))
            {
                lines.Add(line);
                if (bgLines.Count > 0)
                    lines.AddRange(bgLines);
            }
            else if (bgLines.Count > 0)
            {
                // Standalone x-bg line without parent main text
                lines.AddRange(bgLines);
            }
        }

        // Fill missing EndTime ONLY from own words or next NON-BG main line's StartTime
        // (NEVER let an embedded x-bg sub-lyric's begin truncate its parent main line's end!)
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
        string agent,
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
            Agent = agent,
            StartTime = startMs,
            EndTime = endMs,
            IsDuet = isDuet,
            IsBG = isBg
        };

        var originalBuilder = new StringBuilder();
        var words = new List<LyricWord>();
        string pendingPrefix = string.Empty;

        foreach (var node in p.Nodes())
        {
            if (node is XText textNode)
            {
                var txt = textNode.Value;
                if (string.IsNullOrEmpty(txt)) continue;

                if (string.IsNullOrWhiteSpace(txt))
                {
                    // Preserve single inter-word space between timed spans (English, Minnan, CJK phrases)
                    if (words.Count > 0 && !words[^1].Word.EndsWith(' '))
                    {
                        words[^1].Word += " ";
                        originalBuilder.Append(' ');
                    }
                    else if (pendingPrefix.Length > 0 && !pendingPrefix.EndsWith(' '))
                    {
                        pendingPrefix += " ";
                    }
                }
                else
                {
                    // Preserve outer brackets/punctuation (e.g. "(" and ")" around x-bg spans) inside Words!
                    var cleaned = CollapseWhitespace(txt);
                    originalBuilder.Append(cleaned);

                    if (words.Count == 0)
                    {
                        pendingPrefix += cleaned.TrimStart();
                    }
                    else
                    {
                        string trimmed = cleaned.Trim();
                        bool leadingSpace = char.IsWhiteSpace(cleaned[0]);
                        bool trailingSpace = char.IsWhiteSpace(cleaned[^1]);
                        if (IsOpeningPunctuation(trimmed))
                        {
                            if (leadingSpace && !words[^1].Word.EndsWith(' '))
                                words[^1].Word += " ";
                            pendingPrefix += trimmed;
                        }
                        else
                        {
                            if (leadingSpace && !words[^1].Word.EndsWith(' ') && !IsClosingPunctuation(trimmed))
                                words[^1].Word += " ";
                            words[^1].Word += trimmed;
                            if (trailingSpace && !words[^1].Word.EndsWith(' '))
                                words[^1].Word += " ";
                        }
                    }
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
                    string bgAgent = (el.Attribute(NsTtm + "agent")?.Value ?? el.Attribute("agent")?.Value ?? agent).Trim();
                    string bgKey = bgLines.Count == 0 ? $"{key}_bg" : $"{key}_bg{bgLines.Count + 1}";
                    var bgLine = ParseParagraph(
                        el,
                        bgKey,
                        bgAgent,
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
                    string combined = pendingPrefix.Length > 0 ? pendingPrefix + wText : wText;
                    pendingPrefix = string.Empty;
                    words.Add(new LyricWord
                    {
                        StartTime = wStart,
                        EndTime = double.IsNaN(wEnd) ? wStart + 250 : Math.Max(wStart, wEnd),
                        Word = combined
                    });
                }
                else if (words.Count > 0)
                {
                    words[^1].Word += wText;
                }
                else
                {
                    pendingPrefix += wText;
                }
            }
        }

        if (pendingPrefix.Length > 0 && words.Count > 0)
        {
            words[^1].Word += pendingPrefix;
        }

        line.Original = CollapseWhitespace(originalBuilder.ToString()).Trim();
        if (words.Count > 0)
        {
            words[0].Word = words[0].Word.TrimStart();
            words[^1].Word = words[^1].Word.TrimEnd();
            line.Words = words;
            if (double.IsNaN(line.StartTime) || line.StartTime <= 0)
                line.StartTime = words[0].StartTime;
            if (double.IsNaN(line.EndTime) || line.EndTime <= line.StartTime)
                line.EndTime = words[^1].EndTime;
        }

        return line;
    }

    /// <summary>
    /// Extracts main text and any nested <span ttm:role="x-bg"> texts separately from an
    /// iTunesMetadata <text for="L..."> node so background vocals receive their own official
    /// transliteration / translation without polluting the main line.
    /// </summary>
    private static (string MainText, List<string> BgTexts) ExtractMainAndBgTexts(XElement textEl)
    {
        var mainSb = new StringBuilder();
        var bgList = new List<string>();

        foreach (var node in textEl.Nodes())
        {
            if (node is XText t)
            {
                mainSb.Append(t.Value);
            }
            else if (node is XElement child)
            {
                var role = child.Attribute(NsTtm + "role")?.Value ?? child.Attribute("role")?.Value ?? string.Empty;
                if (role.Equals("x-bg", StringComparison.OrdinalIgnoreCase))
                {
                    var bgClean = StripOuterParensIfBalanced(ExtractCleanText(child));
                    if (!string.IsNullOrWhiteSpace(bgClean))
                        bgList.Add(bgClean);
                }
                else
                {
                    mainSb.Append(ExtractCleanText(child));
                }
            }
        }

        return (CollapseWhitespace(mainSb.ToString()).Trim(), bgList);
    }

    private static string StripOuterParensIfBalanced(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        string s = text.Trim();
        if ((s.StartsWith('(') && s.EndsWith(')')) || (s.StartsWith('（') && s.EndsWith('）')))
        {
            string inner = s[1..^1].Trim();
            if (!string.IsNullOrWhiteSpace(inner)) return inner;
        }
        return s;
    }

    private static bool IsOpeningPunctuation(string s)
        => s is "(" or "（" or "[" or "【" or "「" or "『" or "“" or "《";

    private static bool IsClosingPunctuation(string s)
        => s is ")" or "）" or "]" or "】" or "」" or "』" or "”" or "》" or "," or "，" or "." or "。" or "!" or "！" or "?" or "？" or ";" or "；" or ":" or "：";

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
        var sb = new StringBuilder();
        foreach (var node in el.Nodes())
        {
            if (node is XText t) sb.Append(t.Value);
            else if (node is XElement child) sb.Append(ExtractCleanText(child));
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
