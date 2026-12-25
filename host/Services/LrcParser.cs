using System.Globalization;
using System.Text.RegularExpressions;
using AppleMusicLyrics.Models;

namespace AppleMusicLyrics.Services;

public static partial class LrcParser
{
    private static readonly string[] CreditKeywords =
    [
        "作词", "作曲", "编曲", "制作人", "混音", "母带", "录音", "监制", "出品",
        "词：", "曲：", "词:", "曲:", "Lyricist", "Composer", "Arranger", "Producer"
    ];

    public static List<LyricLineDto> ParseLrc(string? lrcText)
    {
        var result = new List<LyricLineDto>();
        if (string.IsNullOrWhiteSpace(lrcText)) return result;

        var rawLines = lrcText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var raw in rawLines)
        {
            var matches = LrcTimeTagRegex().Matches(raw);
            if (matches.Count == 0) continue;

            string body = LrcTimeTagRegex().Replace(raw, string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(body)) continue;

            // Check for enhanced LRC word tags <mm:ss.xx>
            var wordMatches = EnhancedWordTagRegex().Matches(body);

            foreach (Match m in matches)
            {
                double startMs = ParseLrcMatch(m);
                var line = new LyricLineDto
                {
                    StartTime = startMs,
                    EndTime = double.NaN,
                    Original = wordMatches.Count > 0 ? EnhancedWordTagRegex().Replace(body, string.Empty).Trim() : body
                };

                if (wordMatches.Count > 1)
                {
                    line.Words = ParseEnhancedWords(body, startMs);
                }

                if (!string.IsNullOrWhiteSpace(line.Original))
                {
                    result.Add(line);
                }
            }
        }

        result.Sort((a, b) => a.StartTime.CompareTo(b.StartTime));
        FillEndTimes(result);
        return result;
    }

    /// <summary>
    /// Parse NetEase YRC verbatim lyrics: [lineStart,lineDur](wordStart,wordDur,0)word...
    /// </summary>
    public static List<LyricLineDto> ParseYrc(string? yrcText)
    {
        var result = new List<LyricLineDto>();
        if (string.IsNullOrWhiteSpace(yrcText)) return result;

        foreach (var raw in yrcText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var lineMatch = YrcLineRegex().Match(raw);
            if (!lineMatch.Success) continue;

            double startMs = double.Parse(lineMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            double durMs = double.Parse(lineMatch.Groups[2].Value, CultureInfo.InvariantCulture);
            string rest = lineMatch.Groups[3].Value;

            var words = new List<LyricWord>();
            var wordMatches = YrcWordRegex().Matches(rest);
            foreach (Match wm in wordMatches)
            {
                double wStart = double.Parse(wm.Groups[1].Value, CultureInfo.InvariantCulture);
                double wDur = double.Parse(wm.Groups[2].Value, CultureInfo.InvariantCulture);
                string wText = wm.Groups[3].Value;
                if (wText.Length == 0) continue;
                words.Add(new LyricWord
                {
                    StartTime = wStart,
                    EndTime = wStart + Math.Max(10, wDur),
                    Word = wText
                });
            }

            string original = string.Concat(words.Select(w => w.Word)).Trim();
            if (string.IsNullOrWhiteSpace(original)) continue;

            result.Add(new LyricLineDto
            {
                StartTime = startMs,
                EndTime = startMs + Math.Max(100, durMs),
                Original = original,
                Words = words
            });
        }

        result.Sort((a, b) => a.StartTime.CompareTo(b.StartTime));
        FillEndTimes(result);
        return result;
    }

    public static LyricDocumentDto BuildDocumentFromTracks(
        string source,
        string? primaryOriginalText,
        bool isYrc,
        string? translationLrc,
        string? romajiLrc)
    {
        var lines = isYrc ? ParseYrc(primaryOriginalText) : ParseLrc(primaryOriginalText);
        var doc = new LyricDocumentDto
        {
            PrimarySource = source,
            Lines = lines,
            HasWordTiming = isYrc || lines.Any(l => l.Words.Count > 1)
        };

        if (!string.IsNullOrWhiteSpace(translationLrc))
        {
            var transLines = ParseLrc(translationLrc);
            if (transLines.Count > 0 && MergeAuxTrack(doc.Lines, transLines, isTranslation: true, refOriginalLines: null))
            {
                doc.HasTranslation = true;
                doc.TranslationSource = source;
            }
        }

        if (!string.IsNullOrWhiteSpace(romajiLrc))
        {
            var romaLines = ParseLrc(romajiLrc);
            if (romaLines.Count > 0 && MergeAuxTrack(doc.Lines, romaLines, isTranslation: false, refOriginalLines: null))
            {
                doc.HasRomaji = true;
                doc.RomajiSource = source;
            }
        }

        doc.NeedsRomajiFallback = !doc.HasRomaji && TtmlParser.ContainsJapanese(doc.Lines);
        return doc;
    }

    /// <summary>
    /// Merge Chinese translation or Romaji from a secondary source onto primary lyrics
    /// while preserving the primary source's native word-by-word timestamps.
    /// Automatically estimates cross-platform intro offset via median delta when secondary original lines exist.
    /// </summary>
    public static bool MergeAuxTrack(
        List<LyricLineDto> primaryLines,
        List<LyricLineDto> auxLines,
        bool isTranslation,
        List<LyricLineDto>? refOriginalLines = null)
    {
        if (primaryLines.Count == 0 || auxLines.Count == 0) return false;

        // Estimate intro timing offset between primary source (e.g. Apple Music) and secondary source (e.g. NetEase/QQ)
        double estimatedShiftMs = 0;
        if (refOriginalLines is { Count: >= 3 })
        {
            estimatedShiftMs = EstimateTimelineShift(primaryLines, refOriginalLines);
        }

        int mergedCount = 0;
        var usedAux = new HashSet<int>();

        foreach (var line in primaryLines)
        {
            if (line.IsBG) continue;
            if (isTranslation && !string.IsNullOrWhiteSpace(line.TranslatedLyric)) continue;
            if (!isTranslation && !string.IsNullOrWhiteSpace(line.RomanLyric)) continue;

            // Find closest aux line within ±1250ms after offset compensation
            int bestIdx = -1;
            double bestDist = 1250.0;

            for (int j = 0; j < auxLines.Count; j++)
            {
                if (usedAux.Contains(j)) continue;
                var candidate = auxLines[j];
                if (IsCreditLine(candidate.Original)) continue;

                double alignedTime = candidate.StartTime + estimatedShiftMs;
                double dist = Math.Abs(alignedTime - line.StartTime);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    bestIdx = j;
                }
            }

            if (bestIdx >= 0)
            {
                usedAux.Add(bestIdx);
                var text = auxLines[bestIdx].Original.Trim();
                if (!string.IsNullOrWhiteSpace(text) && !string.Equals(text, line.Original, StringComparison.OrdinalIgnoreCase))
                {
                    if (isTranslation) line.TranslatedLyric = text;
                    else line.RomanLyric = text;
                    mergedCount++;
                }
            }
        }

        return mergedCount >= Math.Max(2, primaryLines.Count / 6);
    }

    private static double EstimateTimelineShift(List<LyricLineDto> primary, List<LyricLineDto> secondary)
    {
        var deltas = new List<double>();
        foreach (var p in primary)
        {
            string pNorm = NormalizeTextForAlign(p.Original);
            if (pNorm.Length < 4) continue;

            LyricLineDto? match = null;
            double bestDiff = 6000;
            foreach (var s in secondary)
            {
                string sNorm = NormalizeTextForAlign(s.Original);
                if (sNorm.Length < 4) continue;
                if (pNorm == sNorm || pNorm.Contains(sNorm) || sNorm.Contains(pNorm))
                {
                    double diff = Math.Abs(p.StartTime - s.StartTime);
                    if (diff < bestDiff)
                    {
                        bestDiff = diff;
                        match = s;
                    }
                }
            }

            if (match is not null)
            {
                deltas.Add(p.StartTime - match.StartTime);
            }
        }

        if (deltas.Count < 2) return 0;
        deltas.Sort();
        double median = deltas[deltas.Count / 2];
        return Math.Abs(median) <= 5000 ? median : 0;
    }

    private static string NormalizeTextForAlign(string text)
        => NonAlnumUnicodeRegex().Replace(text.ToLowerInvariant(), string.Empty);

    private static bool IsCreditLine(string text)
        => CreditKeywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase));

    private static List<LyricWord> ParseEnhancedWords(string body, double lineStartMs)
    {
        var words = new List<LyricWord>();
        var matches = EnhancedWordTagRegex().Matches(body);
        for (int i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            double wStart = ParseLrcMatch(m);
            int textStart = m.Index + m.Length;
            int textEnd = i + 1 < matches.Count ? matches[i + 1].Index : body.Length;
            string wText = body[textStart..textEnd];
            if (wText.Length == 0) continue;
            double wEnd = i + 1 < matches.Count ? ParseLrcMatch(matches[i + 1]) : wStart + 350;
            words.Add(new LyricWord
            {
                StartTime = wStart,
                EndTime = Math.Max(wStart + 20, wEnd),
                Word = wText
            });
        }
        return words;
    }

    private static double ParseLrcMatch(Match m)
    {
        int min = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        int sec = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        string frac = m.Groups[3].Value;
        double ms = frac.Length switch
        {
            0 => 0,
            1 => int.Parse(frac, CultureInfo.InvariantCulture) * 100,
            2 => int.Parse(frac, CultureInfo.InvariantCulture) * 10,
            _ => int.Parse(frac[..3], CultureInfo.InvariantCulture)
        };
        return (min * 60 + sec) * 1000.0 + ms;
    }

    private static void FillEndTimes(List<LyricLineDto> lines)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            var ln = lines[i];
            if (double.IsNaN(ln.EndTime) || ln.EndTime <= ln.StartTime)
            {
                if (i + 1 < lines.Count && lines[i + 1].StartTime > ln.StartTime)
                    ln.EndTime = lines[i + 1].StartTime;
                else
                    ln.EndTime = ln.StartTime + 4500;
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
    }

    [GeneratedRegex(@"\[(\d{1,3}):(\d{2})(?:[\.:](\d{1,3}))?\]")]
    private static partial Regex LrcTimeTagRegex();

    [GeneratedRegex(@"<(\d{1,3}):(\d{2})(?:[\.:](\d{1,3}))?>")]
    private static partial Regex EnhancedWordTagRegex();

    [GeneratedRegex(@"^\[(\d+),(\d+)\](.+)$")]
    private static partial Regex YrcLineRegex();

    [GeneratedRegex(@"\((\d+),(\d+),\d+\)([^\(]*)")]
    private static partial Regex YrcWordRegex();

    [GeneratedRegex(@"[\s\p{P}\p{S}]")]
    private static partial Regex NonAlnumUnicodeRegex();
}
