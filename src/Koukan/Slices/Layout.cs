namespace Koukan.Slices;

/// <summary>枠 (Layout.cshtml) に渡すもの。</summary>
/// <param name="Title">&lt;title&gt;</param>
/// <param name="Path">ナビのいまいる場所 (/ など)。ログインの外の画面は null でナビを出さない</param>
public sealed record LayoutModel(string Title, string? Path)
{
    /// <summary>htmx が変わる所だけを入れ替えて移る画面か。app.js が要素に付くもの (FAX と設定) と、ログインの外は普通に移る</summary>
    public static bool Swaps(string? path) => path is "/" or "/voicemail";
}

/// <summary>ナビの行き先。広い画面は頭の字だけ、狭い画面は下のタブにアイコンと字で出す</summary>
/// <param name="Icon">24 × 24 の線の SVG の中身 (自前で描いた形。色は字の色)</param>
public sealed record NavLink(string Href, string Label, string Icon)
{
    public static readonly NavLink[] All =
    [
        new("/", "履歴", """<circle cx="12" cy="12" r="9"/><path d="M12 7v5l3 2"/>"""),
        new("/voicemail", "留守電", """<circle cx="6.5" cy="12" r="3.5"/><circle cx="17.5" cy="12" r="3.5"/><path d="M6.5 15.5h11"/>"""),
        new("/fax", "FAX", """<path d="M7 9V3h10v6"/><rect x="3" y="9" width="18" height="8" rx="2"/><path d="M7 14h10v7H7z"/>"""),
        new("/settings", "設定", """<path d="M4 7h10M18 7h2M4 17h2M10 17h10"/><circle cx="16" cy="7" r="2"/><circle cx="8" cy="17" r="2"/>"""),
    ];
}
