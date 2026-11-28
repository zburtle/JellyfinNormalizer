using System.Text.RegularExpressions;

namespace JellyfinNormalizer;

public static class Tracks
{
    // Jellyfin has no "commentary" flag, so it is recognized from the track title.
    private static readonly string[] CommentaryWords =
    {
        "commentary", "commentaries", "commentaire", "comentario", "comentário", "comentari",
        "kommentar", "commento", "commentaar", "komentarz", "komentář", "kommentaari",
        "коммент", "комент", "コメンタリー", "解説", "解说", "解說", "评论", "評論", "评述", "코멘터리", "해설",
    };

    private static readonly string[] HearingImpairedPhrases =
        { "hearing impaired", "hard of hearing", "hard-of-hearing", "closed caption", "deaf", "malentendant", "schwerhörig", "hipoacúsicos" };

    /// <summary>
    /// Subtitles for the deaf/hard of hearing (SDH/CC). Uses Jellyfin's flag when set, otherwise the title
    /// ("English SDH", "English [CC]", "Hearing Impaired", ...).
    /// </summary>
    public static bool IsHearingImpaired(StreamInfo s)
    {
        if (s.IsHearingImpaired) return true;
        foreach (var text in new[] { s.Title, s.DisplayTitle })
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            foreach (var p in HearingImpairedPhrases)
                if (text.Contains(p, StringComparison.OrdinalIgnoreCase)) return true;
            // "SDH" and "CC" are short, so only count them as whole words.
            foreach (Match m in Regex.Matches(text, @"\p{L}+"))
                if (m.Value.Equals("sdh", StringComparison.OrdinalIgnoreCase) || m.Value.Equals("cc", StringComparison.OrdinalIgnoreCase))
                    return true;
        }
        return false;
    }

    public static bool IsCommentary(StreamInfo s)
    {
        foreach (var text in new[] { s.Title, s.DisplayTitle })
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            foreach (var w in CommentaryWords)
                if (text.Contains(w, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
