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
