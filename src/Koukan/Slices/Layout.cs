namespace Koukan.Slices;

/// <summary>枠 (Layout.cshtml) に渡すもの。</summary>
/// <param name="Title">&lt;title&gt; と見出し</param>
/// <param name="Path">ナビのいまいる場所 (/ など)。ログインの外の画面は null でナビを出さない</param>
public sealed record LayoutModel(string Title, string? Path);
