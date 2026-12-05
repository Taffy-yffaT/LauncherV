using System.Globalization;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.UI;

namespace LauncherV.Danmaku;

/// <summary>
/// 一条弹幕的<b>芯片结构</b>：单列多行网格，逐条照抄站点
/// （<c>assets/danmaku.css:673-697</c> 的 <c>.danmaku-chip</c> ＋ <c>assets/danmaku-renderer.js:218-239</c>
/// 的 <c>createChip</c> ＋ <c>assets/danmaku-quote.js:308-337</c> 的引用行）。
///
/// <para><b>行序</b>（站点是 <c>display:grid</c>、<c>gap:.18rem</c>、单列，所以每样东西天然各占一行）：</para>
/// <code>
/// 头行（头像 18×18 圆 → 昵称 → 徽章* → 群标签 → ♥数字）   ← 只放身份；匿名 / 管理公告没有身份
/// 引用行（左侧 2px 竖线 + 「昵称：正文」+ 尾部 …）          ← 有 replyTo 才有，插在正文之前
/// 正文                                                     ← 块级独占一行
/// 链接行                                                   ← 仅 AI；我们没有 page / citations 字段，跳过
/// 思考中（鲸鱼 + 哦鲸鲸思考中…）                            ← 仅提问那条，正文下面
/// </code>
///
/// <para><b>单位换算</b>：站点样式表按 96 DPI 写，<c>1rem = 16px</c>、<c>1em =</c> 芯片自己的字号
/// （站点是 <c>clamp(.86rem, 1.1vw, .98rem)</c>，插件里就是 <c>fontScale</c> → <see cref="ChipStyle.FontSize"/>）。
/// 「字号比例」这一档同时缩放 rem 与 em：默认 15px 那一档换出来的就是 CSS 里的原数，改字号只是整体放大缩小。</para>
/// </summary>
internal static class DanmakuChip
{
    /// <summary>默认字号（100% = 15px，和 <c>DanmakuSettings</c> 的基准一致）。</summary>
    private const double BaseFontSize = 15;

    /// <summary>站点 <c>1rem</c> 的像素值（96 DPI 下浏览器根字号）。</summary>
    private const double RemBase = 16;

    /// <summary>站点「哦鲸鲸思考中…」的兜底文案（<c>assets/danmaku.js:472-475</c>）。</summary>
    internal const string ThinkingText = "哦鲸鲸思考中…";

    // —— 点赞色的两个值（assets/danmaku.css:729、738）——
    private static readonly Color LikeIdle = Color.FromArgb(255, 0xFF, 0xA5, 0xB8);
    private static readonly Color LikeHit = Color.FromArgb(255, 0xFF, 0x72, 0x94);

    /// <summary>头像底色，站点的 <c>#5a4158</c>（<c>assets/danmaku.css:1303</c>）。</summary>
    private static readonly Color AvatarBackdrop = Color.FromArgb(255, 0x5A, 0x41, 0x58);

    /// <summary>头像里兜底首字的字色（<c>assets/danmaku.css:1304</c>）。</summary>
    private static readonly Color AvatarInk = Color.FromArgb(255, 0xFF, 0xF1, 0xE3);

    /// <summary>「思考中」药丸的三个色（<c>assets/danmaku.css:1701-1704</c>）。</summary>
    private static readonly Color ThinkingBorder = Color.FromArgb(255, 0x47, 0x66, 0x9B);
    private static readonly Color ThinkingBackdrop = Color.FromArgb(255, 0x19, 0x27, 0x42);
    private static readonly Color ThinkingInk = Color.FromArgb(255, 0xD0, 0xE8, 0xFF);

    /// <summary>历史条目的头行时间色（站点灰紫 <c>--muted</c>）。</summary>
    private static readonly Color HistoryTime = Color.FromArgb(255, 0xCF, 0xC3, 0xE9);

    /// <summary>历史卡片底色 <c>rgba(10, 8, 22, .48)</c> 与边框 <c>rgba(222, 219, 255, .14)</c>（<c>assets/danmaku.css:277-319</c>）。</summary>
    private static readonly Color HistoryCard = Color.FromArgb(122, 0x0A, 0x08, 0x16);
    private static readonly Color HistoryCardBorder = Color.FromArgb(36, 0xDE, 0xDB, 0xFF);

    /// <summary>AI 头像在站点上的固定路径（<c>assets/danmaku-renderer.js:142</c>）。</summary>
    private const string AiAvatarPath = "/assets/ohjingjing-avatar.webp";

    /// <summary>
    /// 七种徽章。<c>assets/danmaku.css:1333-1444</c>（六种）＋ <c>1635-1649</c>（AI），
    /// 文案来自 <c>assets/danmaku-renderer.js:48-56</c> 的 <c>RANK_NAMES</c>。
    /// 每条渐变都是 CSS <c>linear-gradient(115deg, …)</c> 的那串色标，逐个抄。
    /// </summary>
    private static readonly BadgeSpec[] Badges =
    [
        new("owner", "站长",
            Color.FromArgb(255, 0xFF, 0xF7, 0xF3), Color.FromArgb(255, 0xD9, 0x89, 0x85),
            [
                (0.00, 0x4C101E), (0.12, 0x77182E), (0.24, 0x9E263F), (0.30, 0xAB4B48), (0.38, 0x8E1B32),
                (0.50, 0x651424), (0.62, 0xA22640), (0.70, 0xA94C48), (0.84, 0x78172B), (1.00, 0x9A2943),
            ]),
        new("admin", "管理",
            Color.FromArgb(255, 0x10, 0x24, 0x3A), Color.FromArgb(255, 0xD4, 0xE6, 0xF2),
            [
                (0.00, 0x6F98BD), (0.12, 0x86B1D8), (0.24, 0xC7DEEF), (0.30, 0xEAF5FB), (0.38, 0xA9CBE5),
                (0.50, 0x7398BC), (0.62, 0x9FC5E2), (0.70, 0xD9EBF6), (0.84, 0x6B91B8), (1.00, 0xA6C8E2),
            ]),
        new("moderator", "纪委",
            Color.FromArgb(255, 0x2A, 0x1B, 0x38), Color.FromArgb(255, 0xE5, 0xD6, 0xEF),
            [
                (0.00, 0x9B82AE), (0.12, 0xB39CC3), (0.24, 0xD6C5E1), (0.30, 0xF4EEF8), (0.38, 0xB8A0CA),
                (0.50, 0xA28AB5), (0.62, 0xDECEE8), (0.70, 0xF0E8F5), (0.84, 0x9A80AF), (1.00, 0xC8B5D7),
            ]),
        new("sponsor", "共创",
            Color.FromArgb(255, 0x2B, 0x1A, 0x00), Color.FromArgb(255, 0xF7, 0xE3, 0xA1),
            [
                (0.00, 0xB9852D), (0.12, 0xC9942C), (0.24, 0xF6DD8A), (0.30, 0xFFF4C4), (0.38, 0xD9A93B),
                (0.50, 0xBB8831), (0.62, 0xF3D47A), (0.70, 0xFFE9A6), (0.84, 0xB07D12), (1.00, 0xE8BD55),
            ]),
        new("star-scout", "星探",
            Color.FromArgb(255, 0xFF, 0xF0, 0xFF), Color.FromArgb(255, 0xE9, 0xA6, 0xFF),
            [
                (0.00, 0x3F145F), (0.12, 0x63228B), (0.24, 0xB65BE0), (0.30, 0xF0B6FF), (0.38, 0x7E30AD),
                (0.50, 0x4B176D), (0.62, 0xCF73EE), (0.70, 0xF6C9FF), (0.84, 0x5C1D83), (1.00, 0xA948CA),
            ]),
        new("vice-city", "罪都",
            Color.FromArgb(255, 0x74, 0x33, 0x4B), Color.FromArgb(255, 0xF3, 0xD1, 0x7F),
            [
                (0.00, 0xDC7699), (0.23, 0xF4A1C0), (0.39, 0xFFE7A0), (0.46, 0xFFF4D1), (0.58, 0xE994B1),
                (0.76, 0xF6C86F), (1.00, 0xDA7899),
            ]),
        new("ai", "AI 纪委",
            Color.FromArgb(255, 0xFF, 0xF1, 0xC7), Color.FromArgb(255, 0xD9, 0xAD, 0x65),
            [
                (0.00, 0x131F59), (0.14, 0x243D9B), (0.26, 0x3955BF), (0.33, 0x5E472A), (0.40, 0x2D468E),
                (0.52, 0x192E76), (0.65, 0x364FBA), (0.72, 0x694F32), (0.81, 0x243D9B), (1.00, 0x182A70),
            ]),
    ];

    /// <summary>AI 头像只下载一次（同一个地址反复 new BitmapImage 会反复发请求）。</summary>
    private static BitmapImage? _aiAvatar;
    private static bool _aiAvatarUnavailable;

    /// <summary>一次画芯片用到的度量：字号 / 三个开关 / 底色边色 / 站点根地址 / 日志出口。</summary>
    internal readonly record struct ChipStyle
    {
        /// <summary>正文的字号（设置里的 <c>fontScale</c> 换算出来的 DIP）。</summary>
        internal required double FontSize { get; init; }

        /// <summary>气泡底色（画布已经按「气泡透明度」调过 alpha）。</summary>
        internal required Color Surface { get; init; }

        /// <summary>气泡边框色（同上）。</summary>
        internal required Color Border { get; init; }

        internal bool ShowAvatars { get; init; }

        internal bool ShowBadges { get; init; }

        internal bool ShowLikes { get; init; }

        /// <summary>窗口风格是直角档（<c>ControlCornerRadius</c> = 0）时为真：圆角全部归零。</summary>
        internal bool SquareCorners { get; init; }

        /// <summary>站点来源（<c>https://host/</c>），拼 AI 头像的绝对地址；空 = 不加载图。</summary>
        internal string Origin { get; init; }

        /// <summary>日志出口（头像加载这类异步结果要报一句，否则「图没出来」无从判断）。</summary>
        internal Action<string>? Note { get; init; }

        /// <summary>字号比例：1rem 与所有 CSS 里的绝对像素都乘它。</summary>
        internal double Zoom => FontSize / BaseFontSize;

        /// <summary>站点的 <c>1rem</c>，按当前字号比例换算成 DIP。</summary>
        internal double Rem => RemBase * Zoom;

        /// <summary>行距 <c>gap: .18rem</c>（<c>assets/danmaku.css:680</c>）。</summary>
        internal double RowGap => 0.18 * Rem;

        /// <summary>内边距 <c>.42rem .68rem</c>（<c>assets/danmaku.css:684</c>）。</summary>
        internal double PadY => 0.42 * Rem;

        internal double PadX => 0.68 * Rem;

        /// <summary>圆角 <c>14px</c>（<c>assets/danmaku.css:686</c>），直角档归零。</summary>
        internal double Radius => SquareCorners ? 0 : 14 * Zoom;

        /// <summary>头行字号覆盖：历史面板是 <c>.7rem</c>（<c>assets/danmaku.css:289</c>），不是芯片的 <c>.74em</c>；0 = 用 .74em。</summary>
        internal double HeadFontOverride { get; init; }

        /// <summary>头行字号 = 正文的 <c>.74em</c>（<c>assets/danmaku.css:1294</c>）。</summary>
        internal double HeadFont => HeadFontOverride > 0 ? HeadFontOverride : 0.74 * FontSize;

        /// <summary>历史条目里的时间 <c>.62rem</c>（<c>assets/danmaku.css:290</c>）。</summary>
        internal double TimeFont => 0.62 * Rem;

        /// <summary>头行内间隙 <c>.32rem</c>（<c>assets/danmaku.css:1293</c>）。</summary>
        internal double HeadGap => 0.32 * Rem;

        /// <summary>头像 <c>18×18</c>、圆 <c>50%</c>（<c>assets/danmaku.css:1300-1302</c>）。</summary>
        internal double Avatar => 18 * Zoom;

        /// <summary>头像里的兜底首字 <c>.64rem</c>、字重 700（<c>assets/danmaku.css:1305-1306</c>）。</summary>
        internal double AvatarFont => 0.64 * Rem;

        /// <summary>点赞数字 <c>.63rem</c>、心形图标 <c>.76rem</c>（<c>assets/danmaku.css:730、736</c>）。</summary>
        internal double LikeFont => 0.63 * Rem;

        internal double HeartFont => 0.76 * Rem;

        /// <summary>引用行 <c>.69rem</c>、左侧 <c>2px</c> 竖线（<c>assets/danmaku-quote.css:99-107</c>）。</summary>
        internal double QuoteFont => 0.69 * Rem;

        internal double QuoteRule => 2 * Zoom;

        /// <summary>引用行最大宽度 <c>min(100%, 15rem)</c>（<c>assets/danmaku-quote.css:97</c>）。</summary>
        internal double QuoteMax => 15 * Rem;

        /// <summary>站点历史卡片：<c>padding .6rem .65rem</c>、圆角 9（<c>assets/danmaku.css:277-319</c>）。</summary>
        internal double CardPadY => 0.6 * Rem;

        internal double CardPadX => 0.65 * Rem;

        internal double CardRadius => SquareCorners ? 0 : 9 * Zoom;

        internal double CardFont => 0.84 * Rem;
    }

    /// <summary>一种徽章的静态描述（文案 + 文字色 + 边色 + 金属渐变的色标）。</summary>
    private sealed record BadgeSpec(string Key, string Label, Color Ink, Color Border,
        IReadOnlyList<(double Offset, uint Rgb)> Stops);

    /// <summary>
    /// 画好的一条芯片。对外只暴露「能改什么」：点赞计数 / 思考中 / 日志描述 ——
    /// 画布拿着它就能在点赞回来时立刻改数字、变粉、撤掉思考中，不用重建元素。
    /// </summary>
    internal sealed class ChipVisual
    {
        private readonly TextBlock? _likeCount;
        private readonly TextBlock? _likeHeart;
        private readonly FrameworkElement? _likePanel;
        private readonly ThinkingBadge? _thinking;

        internal ChipVisual(FrameworkElement root, TextBlock? likeCount, TextBlock? likeHeart,
            FrameworkElement? likePanel, ThinkingBadge? thinking,
            bool hasHead, bool likeable, string avatar, string badges, string quote)
        {
            Root = root;
            _likeCount = likeCount;
            _likeHeart = likeHeart;
            _likePanel = likePanel;
            _thinking = thinking;
            HasHead = hasHead;
            Likeable = likeable;
            HasQuote = quote.Length > 0;
            AvatarKind = avatar;
            BadgeText = badges;
            QuoteText = quote;
            if (likeCount is not null)
                UpdateLike(0, liked: false);
        }

        /// <summary>芯片自己（飞行态是 <see cref="Border"/>，历史条目是卡片）。</summary>
        internal FrameworkElement Root { get; }

        /// <summary>当前显示在 ♥ 后面的数（-1 = 这条没有点赞这一行）。</summary>
        internal int Likes { get; private set; } = -1;

        /// <summary>这条能不能点（管理公告不算；站点 <c>!isModeration</c>）。</summary>
        internal bool Likeable { get; }

        /// <summary>有没有身份头行（匿名 / 管理公告没有）。</summary>
        internal bool HasHead { get; }

        /// <summary>有没有引用行。</summary>
        internal bool HasQuote { get; }

        /// <summary>有没有「思考中」这一行（普通弹幕都有位置，默认收起；管理公告没有）。</summary>
        internal bool HasThinking => _thinking is not null;

        /// <summary>这一行本身（画布要靠它判断淡出是否结束、要不要收起）。</summary>
        internal ThinkingBadge? Thinking => _thinking;

        /// <summary>头像这一格画的是什么：<c>无</c> / <c>首字「哦」</c> / <c>图（首字兜底）</c>。</summary>
        internal string AvatarKind { get; }

        /// <summary>徽章文案（例如 <c>站长+共创</c>），没有徽章就是空串。</summary>
        internal string BadgeText { get; }

        /// <summary>引用行的完整文字（日志里用）。</summary>
        internal string QuoteText { get; }

        /// <summary>把计数 / 颜色写进去。</summary>
        internal void UpdateLike(int count, bool liked)
        {
            Likes = count;
            if (_likeCount is null || _likePanel is null)
                return;

            _likeCount.Text = count > 99 ? "99+" : Math.Max(0, count).ToString(CultureInfo.InvariantCulture);
            // 站点：有赞（或点过）不透明，0 赞时 64% 透明；点过之后整块变粉（assets/danmaku.css:732-738）。
            _likePanel.Opacity = liked || count > 0 ? 1 : 0.64;
            var brush = new SolidColorBrush(liked ? LikeHit : LikeIdle);
            _likeCount.Foreground = brush;
            if (_likeHeart is not null)
                _likeHeart.Foreground = brush;
        }

        /// <summary>「哦鲸鲸思考中…」那一行：<c>ai-thinking</c> 的 pending / done。</summary>
        internal void SetThinking(bool pending, string text)
        {
            if (_thinking is null)
                return;
            if (pending)
                _thinking.Show(text);
            else
                _thinking.Hide();
        }

        /// <summary>文案每秒刷一次（站点 <c>syncThinkingClock</c> 的 1s 间隔，<c>assets/danmaku.js:572-584</c>）。</summary>
        internal void RepaintThinking(string text) => _thinking?.Show(text);

        /// <summary>一行中文，把每段「有 / 无」写清楚，直接进日志。</summary>
        internal string Describe()
        {
            string head = HasHead ? "有" : "无（匿名 / 管理公告）";
            string likes = Likes < 0 ? "无" : $"♥{Likes}{(Likes == 0 ? "（淡 64%）" : string.Empty)}";
            return string.Format(CultureInfo.InvariantCulture,
                "头行={0} 头像={1} 徽章={2} 点赞={3} 引用={4} 思考中={5}",
                head,
                HasHead ? AvatarKind : "无",
                BadgeText.Length > 0 ? BadgeText : "无",
                likes,
                HasQuote ? $"有「{Shorten(QuoteText)}」" : "无",
                HasThinking ? "有位置（默认收起）" : "无");
        }

        private static string Shorten(string text) => text.Length <= 16 ? text : string.Concat(text.AsSpan(0, 16), "…");
    }

    /// <summary>
    /// 画一条飞行中的芯片。<paramref name="maxWidth"/> 是列宽算出来的上限（无限 = 不限宽）；
    /// <paramref name="quoteText"/> 非空就插一行引用（引用回复 / AI 回答的「提问者：问题」）。
    /// </summary>
    internal static ChipVisual Build(DanmakuMessage message, DanmakuPalette palette, ChipStyle style,
        double maxWidth, bool wrap, string quoteText)
    {
        var rows = new Grid { RowSpacing = style.RowGap };
        return Compose(rows, message, palette, style, maxWidth, wrap, quoteText,
            history: false, timeText: string.Empty);
    }

    /// <summary>
    /// 画历史面板里的一条：站点是「卡片 + 头行（多一个时间）+ 正文 + 引用行」，
    /// 引用在正文<b>之后</b>（和飞行中的芯片相反，<c>assets/danmaku.js:2063</c>）。
    /// </summary>
    internal static ChipVisual BuildHistoryItem(DanmakuMessage message, DanmakuPalette palette, ChipStyle style,
        string quoteText)
    {
        var rows = new Grid { RowSpacing = style.RowGap };
        return Compose(rows, message, palette, style, double.PositiveInfinity, wrap: true, quoteText,
            history: true, timeText: FormatTime(message.CreatedAt));
    }

    /// <summary>昵称首字当头像兜底；按码位取，别把 emoji 昵称的代理对切成两半。</summary>
    internal static string InitialOf(string text)
    {
        if (text.Length == 0)
            return "游";
        return char.IsHighSurrogate(text[0]) && text.Length > 1 ? text[..2] : text[..1];
    }

    /// <summary>站点 <c>appendIdentity</c> 的兜底名（<c>assets/danmaku-renderer.js:129</c>）。</summary>
    internal static string DisplayName(DanmakuMessage message)
    {
        if (message.Nickname.Length > 0)
            return message.Nickname;
        if (message.Member)
            return "用户";
        if (message.Admin || message.Staff.Length > 0)
            return "管理员";
        return message.IsAi ? "哦鲸鲸" : "游客";
    }

    /// <summary>
    /// 「匿名」判定：没有昵称、也没有任何身份标记。站点是服务端给 <c>anonymous:true</c> 才整行不建
    /// （<c>assets/danmaku-renderer.js:128</c>）；我们没解析这个字段（<c>DanmakuStream</c> 不在本次改动范围），
    /// 只能退化成「没名没分 = 匿名」—— 这条差异写在交付报告里。
    /// </summary>
    private static bool IsAnonymous(DanmakuMessage message) =>
        message.Nickname.Length == 0 && !message.Member && !message.Admin &&
        message.Staff.Length == 0 && !message.Sponsor && !message.IsAi && !message.IsModeration;

    /// <summary>把一条芯片的行拼起来（飞行与历史两处共用，只有卡片外观与引用位置不同）。</summary>
    private static ChipVisual Compose(Grid rows, DanmakuMessage message, DanmakuPalette palette, ChipStyle style,
        double maxWidth, bool wrap, string quoteText, bool history, string timeText)
    {
        bool likeable = !message.IsModeration;
        bool anonymous = IsAnonymous(message);
        int row = 0;

        // —— 头行（匿名时只剩「右边那个 ♥」，站点就是这样：chip 只剩 ♥ 和正文）——
        (FrameworkElement head, TextBlock? count, TextBlock? heart, FrameworkElement? panel, string avatar,
            string badges) = BuildHead(message, palette, style, maxWidth, anonymous, history, timeText);
        rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(head, row++);
        rows.Children.Add(head);

        // —— 引用行（飞行态在正文之前）——
        if (quoteText.Length > 0 && !history)
        {
            Border quote = BuildQuote(quoteText, palette, style);
            rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(quote, row++);
            rows.Children.Add(quote);
        }

        // —— 正文（站点芯片 `font: 600 …`，assets/danmaku.css:689）——
        var body = new TextBlock
        {
            Text = message.Text,
            FontSize = history ? style.CardFont : style.FontSize,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            Foreground = new SolidColorBrush(palette.Ink),
            IsTextSelectionEnabled = false,
        };
        rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(body, row++);
        rows.Children.Add(body);

        // —— 引用行（历史里排在正文之后）——
        if (quoteText.Length > 0 && history)
        {
            Border quote = BuildQuote(quoteText, palette, style);
            rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(quote, row++);
            rows.Children.Add(quote);
        }

        // —— 思考中（长在<b>提问那条</b> chip 的正文下面；站点 ai-thinking 的 UI，assets/danmaku.js:498-544）——
        // 每条普通弹幕都留这一行（默认收起）：谁也不知道哪条会被 @ 提问，等 ai-thinking 的 pending 到了再亮。
        ThinkingBadge? thinking = null;
        if (!history && !message.IsModeration)
        {
            thinking = new ThinkingBadge(style);
            rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(thinking.Root, row);
            rows.Children.Add(thinking.Root);
        }

        FrameworkElement root;
        if (history)
        {
            var card = new Border
            {
                Background = new SolidColorBrush(HistoryCard),
                BorderBrush = new SolidColorBrush(HistoryCardBorder),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(style.CardRadius),
                Padding = new Thickness(style.CardPadX, style.CardPadY, style.CardPadX, style.CardPadY),
                Child = rows,
                // 站点历史条目点行内任何位置就点赞（assets/danmaku.js:3702-3707）。
                IsHitTestVisible = likeable,
            };
            AutomationProperties.SetName(card, DisplayName(message));
            root = card;
        }
        else
        {
            root = new Border
            {
                Background = new SolidColorBrush(style.Surface),
                BorderBrush = new SolidColorBrush(style.Border),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(style.Radius),
                Padding = new Thickness(style.PadX, style.PadY, style.PadX, style.PadY),
                MaxWidth = maxWidth,
                // 站点：整层 pointer-events:none，只有能点赞的芯片把指针打开（assets/danmaku.css:715-721）。
                // 光标没法跟着变成手型：WinUI 的 Border 是密封类，ProtectedCursor 只能在子类里设。
                IsHitTestVisible = likeable,
                Child = rows,
            };
        }

        return new ChipVisual(root, count, heart, panel, thinking,
            hasHead: !anonymous, likeable, avatar, badges, quoteText);
    }

    /// <summary>
    /// 头行：<c>flex</c>、<c>gap .32rem</c>、字号 <c>.74em</c>；点赞靠 <c>margin-inline-start:auto</c>
    /// 顶到最右。这里用「Auto / * / Auto」三列网格实现同一个效果：芯片比头行宽时数字贴右缘。
    /// </summary>
    private static (FrameworkElement Head, TextBlock? Count, TextBlock? Heart, FrameworkElement? Panel,
        string Avatar, string Badges) BuildHead(DanmakuMessage message, DanmakuPalette palette, ChipStyle style,
        double maxWidth, bool anonymous, bool history, string timeText)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = style.HeadGap,
            VerticalAlignment = VerticalAlignment.Center,
        };

        string avatarKind = "无";
        string badgeText = string.Empty;
        double fixedWidth = 0;
        int items = 0;
        TextBlock? name = null;

        if (!anonymous)
        {
            string display = DisplayName(message);

            // 头像只有成员与 AI 有（assets/danmaku-renderer.js:130）。
            if (style.ShowAvatars && (message.Member || message.IsAi))
            {
                (FrameworkElement avatar, avatarKind) = BuildAvatar(message, display, style);
                content.Children.Add(avatar);
                fixedWidth += style.Avatar;
                items++;
            }

            name = new TextBlock
            {
                Text = display,
                FontSize = style.HeadFont,
                // 站点是 font-weight: 730，WinRT 的字体粗细只有整数档，730 落在 Bold(700)。
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(palette.Ink),
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            content.Children.Add(name);
            items++;

            // 徽章：AI 只有一个「AI 纪委」；其余按 staff → sponsor 的顺序（assets/danmaku-renderer.js:151-161）。
            if (style.ShowBadges)
            {
                foreach (BadgeSpec spec in ResolveBadges(message))
                {
                    Border badge = BuildBadge(spec, style);
                    badge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    fixedWidth += badge.DesiredSize.Width;
                    items++;
                    content.Children.Add(badge);
                    badgeText = badgeText.Length == 0 ? spec.Label : badgeText + "+" + spec.Label;
                }
            }
        }

        Grid.SetColumn(content, 0);
        grid.Children.Add(content);

        TextBlock? count = null;
        TextBlock? heart = null;
        FrameworkElement? panel = null;
        if (style.ShowLikes && !message.IsModeration)
        {
            (panel, count, heart) = BuildLike(style);
            panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Grid.SetColumn(panel, 2);
            grid.Children.Add(panel);
        }

        if (history && timeText.Length > 0)
        {
            // 站点历史头行里多一个时间：月-日 时:分（Asia/Shanghai，assets/danmaku.js:65-67）。
            var time = new TextBlock
            {
                Text = timeText,
                FontSize = style.TimeFont,
                Foreground = new SolidColorBrush(HistoryTime),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(style.HeadGap, 0, style.HeadGap, 0),
            };
            Grid.SetColumn(time, 1);
            time.HorizontalAlignment = HorizontalAlignment.Left;
            grid.Children.Add(time);
        }

        // 昵称是唯一能让位的：把剩下的宽度给它，超了就省略号（站点 text-overflow: ellipsis）。
        if (name is not null && double.IsFinite(maxWidth))
        {
            double gaps = Math.Max(0, items - 1) * style.HeadGap + style.HeadGap;
            double budget = maxWidth - style.PadX * 2 - fixedWidth - gaps;
            if (panel is not null)
                budget -= panel.DesiredSize.Width;
            name.MaxWidth = Math.Max(16, budget);
        }

        return (grid, count, heart, panel, avatarKind, badgeText);
    }

    /// <summary>
    /// 头像：<c>18×18</c> 圆、底 <c>#5a4158</c>、内容是昵称首字；AI 再叠一张站点头像，
    /// <b>图加载成功才显示</b>，失败就留着首字（<c>assets/danmaku-renderer.js:131-146</c>）。
    /// </summary>
    private static (FrameworkElement Element, string Kind) BuildAvatar(DanmakuMessage message, string display,
        ChipStyle style)
    {
        var grid = new Grid
        {
            Width = style.Avatar,
            Height = style.Avatar,
            Background = new SolidColorBrush(AvatarBackdrop),
            CornerRadius = new CornerRadius(style.Avatar / 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        grid.Children.Add(new TextBlock
        {
            Text = InitialOf(display),
            FontSize = style.AvatarFont,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(AvatarInk),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });

        ImageSource? source = message.IsAi ? AiAvatarSource(style) : null;
        if (source is null)
            return (grid, $"首字「{InitialOf(display)}」");

        var image = new Image
        {
            Stretch = Stretch.UniformToFill,
            Visibility = Visibility.Collapsed,
        };
        // 先挂事件再给 Source：同一个 BitmapImage 第二次用时可能已经在缓存里，
        // Source 一赋值 ImageOpened 就同步来了，后挂的处理器永远等不到。
        image.ImageOpened += (_, _) =>
        {
            image.Visibility = Visibility.Visible;
            style.Note?.Invoke("AI 头像：图加载成功，已盖在首字上");
        };
        image.Source = source;
        if (source is BitmapImage { PixelWidth: > 0 })
            image.Visibility = Visibility.Visible;
        grid.Children.Add(image);
        return (grid, "图（首字兜底）");
    }

    /// <summary>
    /// AI 头像的绝对地址。站点写死 <c>/assets/ohjingjing-avatar.webp</c>，主机名跟着弹幕流地址走
    /// （换镜像时图也跟着换，不会还去官方站拿图）。
    /// </summary>
    private static ImageSource? AiAvatarSource(ChipStyle style)
    {
        if (_aiAvatarUnavailable)
            return null;
        if (_aiAvatar is not null)
            return _aiAvatar;
        if (style.Origin.Length == 0 || !Uri.TryCreate(style.Origin, UriKind.Absolute, out Uri? origin))
            return null;

        try
        {
            var bitmap = new BitmapImage
            {
                UriSource = new Uri(origin, AiAvatarPath),
                DecodePixelWidth = 36,
            };
            bitmap.ImageFailed += (_, _) =>
            {
                _aiAvatarUnavailable = true;
                style.Note?.Invoke("AI 头像：图没取到，保留昵称首字兜底");
            };
            _aiAvatar = bitmap;
            return bitmap;
        }
        catch (Exception error) when (error is UriFormatException or ArgumentException)
        {
            _aiAvatarUnavailable = true;
            style.Note?.Invoke($"AI 头像：地址不成立（{error.GetType().Name}），保留首字兜底");
            return null;
        }
    }

    /// <summary>
    /// 这条弹幕该挂哪些徽章。站点顺序规则是 <c>visibleRankTags</c>（<c>assets/danmaku-renderer.js:111-116</c>）：
    /// AI 只有「AI 纪委」；否则 <c>[staff, sponsor]</c>，即 staff 在前、共创在后。
    ///
    /// <para>两个受数据限制的：星探 / 罪都在站点由服务端下发的 <c>rankTags</c> 决定，我们没解析这个字段
    /// （<c>DanmakuStream</c> 不在本次改动范围）。这里用「这条弹幕自己的装饰色」当桥：
    /// <c>star-scout</c> 色 → 星探，<c>vice-city-pink</c> 色 → 罪都（色与徽章是同一件装扮）。</para>
    /// </summary>
    private static IEnumerable<BadgeSpec> ResolveBadges(DanmakuMessage message)
    {
        if (message.IsAi)
        {
            yield return Find("ai")!;
            yield break;
        }

        string staff = message.Staff.Trim().ToLowerInvariant();
        if (staff.Length > 0)
        {
            string key = staff switch
            {
                "owner" => "owner",
                "admin" => "admin",
                "moderator" => "moderator",
                _ => message.Admin ? "admin" : string.Empty,
            };
            if (key.Length > 0 && Find(key) is { } spec)
                yield return spec;
        }
        else if (message.Admin && Find("admin") is { } admin)
        {
            yield return admin;
        }

        string color = message.Color.Trim().ToLowerInvariant();
        if (string.Equals(color, "star-scout", StringComparison.Ordinal) && Find("star-scout") is { } scout)
            yield return scout;
        else if (string.Equals(color, "vice-city-pink", StringComparison.Ordinal) && Find("vice-city") is { } vice)
            yield return vice;

        if (message.Sponsor && Find("sponsor") is { } sponsor)
            yield return sponsor;
    }

    private static BadgeSpec? Find(string key)
    {
        foreach (BadgeSpec spec in Badges)
        {
            if (string.Equals(spec.Key, key, StringComparison.Ordinal))
                return spec;
        }
        return null;
    }

    /// <summary>
    /// 文字小块：<c>padding .15em .22em</c>、<c>radius .28em</c>、<c>1px</c> 同色边、字号 <c>.9em</c>、
    /// 字重 750（→ Bold）、115° 金属渐变（<c>assets/danmaku.css:1311-1444</c>）。
    /// </summary>
    private static Border BuildBadge(BadgeSpec spec, ChipStyle style)
    {
        double font = 0.9 * style.HeadFont;
        var brush = new LinearGradientBrush
        {
            // CSS 的 115deg：方向差不多是「从左下往右上、略往下」，徽章很小，用一条近似直线代替。
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0.2),
        };
        foreach ((double offset, uint rgb) in spec.Stops)
        {
            brush.GradientStops.Add(new GradientStop
            {
                Offset = offset,
                Color = Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb),
            });
        }

        return new Border
        {
            Background = brush,
            BorderBrush = new SolidColorBrush(spec.Border),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(0.28 * font),
            Padding = new Thickness(0.22 * font, 0.15 * font, 0.22 * font, 0.15 * font),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = spec.Label,
                FontSize = font,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(spec.Ink),
                TextWrapping = TextWrapping.NoWrap,
            },
        };
    }

    /// <summary>
    /// 点赞数：<c>♥ 12</c>、字号 <c>.63rem</c>、心形 <c>.76rem</c>、数字占 <c>2.6ch</c> 的等宽位，
    /// 0 也显示（64% 透明）、<c>99+</c> 封顶、点过变粉（<c>assets/danmaku.css:723-738</c>）。
    /// </summary>
    private static (FrameworkElement Panel, TextBlock Count, TextBlock Heart) BuildLike(ChipStyle style)
    {
        var heart = new TextBlock
        {
            // 站点用 SVG 的 #heart 图标；插件不加载站点图标，用字形代替（Segoe UI Symbol 有这个字符）。
            Text = "♥",
            FontSize = style.HeartFont,
            FontFamily = new FontFamily("Segoe UI Symbol, Segoe UI"),
            Foreground = new SolidColorBrush(LikeIdle),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var count = new TextBlock
        {
            Text = "0",
            FontSize = style.LikeFont,
            // 站点给数字留 inline-size: 2.6ch，一到两位数时不会把整行推来推去。
            MinWidth = style.LikeFont * 2.6 * 0.55,
            Foreground = new SolidColorBrush(LikeIdle),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2 * style.Zoom,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Opacity = 0.64,
        };
        panel.Children.Add(heart);
        panel.Children.Add(count);
        return (panel, count, heart);
    }

    /// <summary>
    /// 引用行：左侧 <c>2px</c> 竖线、左内边距 <c>.36rem</c> 右 <c>.08rem</c>、字号 <c>.69rem</c>、
    /// 字重 650（→ SemiBold）、单行 nowrap + 尾部省略号、最大 <c>min(100%, 15rem)</c>
    /// （<c>assets/danmaku-quote.css:90-122</c>）。竖线用芯片的主色。
    /// </summary>
    private static Border BuildQuote(string text, DanmakuPalette palette, ChipStyle style) =>
        new()
        {
            BorderBrush = new SolidColorBrush(palette.Accent),
            BorderThickness = new Thickness(style.QuoteRule, 0, 0, 0),
            Padding = new Thickness(0.36 * style.Rem, 0, 0.08 * style.Rem, 0),
            MaxWidth = style.QuoteMax,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = new TextBlock
            {
                Text = text,
                FontSize = style.QuoteFont,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(palette.Ink),
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
            },
        };

    /// <summary>
    /// 「哦鲸鲸思考中…」徽章：一头鲸尾<b>帧动画</b> + 相位文案，长在提问 chip 的正文下面一行。
    ///
    /// <para><b>几何</b>照抄站点 <c>.danmaku-activity.is-badge</c>（<c>assets/danmaku-activity.css:282-305</c>）：
    /// 一颗药丸、鲸尾 <c>1.5rem</c> 宽（宽高比 5:4）、内部 <c>gap .22rem</c>、字号 <c>.72rem</c>；
    /// 徽章态下不显示条数、多行文案与计时。进出场 180ms（<c>assets/danmaku-activity.css:56</c>）。</para>
    ///
    /// <para><b>鲸尾</b>就是站点那份 APNG（DeepSeek Harness，MIT）拆出来的 60 帧 @20fps ——
    /// 拆帧与染色过程写在 <c>plugins/com.launcher.danmaku/assets/whale/README.md</c>，许可见同目录
    /// <c>LICENSE.txt</c>（分发时必须一起带走）。WinUI 的 <see cref="Image"/> 不会播 APNG，
    /// 所以这里是<b>唯一</b>的逐帧场景：50ms 换一张预载好的图，只在徽章存在期间跑，收起时停表并回到第 1 帧。</para>
    /// </summary>
    internal sealed class ThinkingBadge
    {
        /// <summary>APNG 的 20fps → 50ms 一帧。</summary>
        private const double FrameIntervalMs = 50;

        /// <summary>进场 / 退场时长（站点 <c>THINKING_EXIT_MS</c> = 180ms）。</summary>
        private const double FadeMs = 180;

        private static ImageSource[]? _whaleFrames;
        private static bool _whaleFramesTried;

        private readonly Border _row;
        private readonly TextBlock _label;
        private readonly Image _whale;
        private DispatcherQueueTimer? _timer;
        private TypedEventHandler<DispatcherQueueTimer, object>? _tick;
        private int _frame;
        private long _collapseAt;

        internal ThinkingBadge(ChipStyle style)
        {
            double font = 0.72 * style.Rem;
            _whale = new Image
            {
                // 站点：inline-size 1.5rem、宽高比 5/4（28×28 的素材等比塞进 24×19.2 的框里）。
                Width = 1.5 * style.Rem,
                Height = 1.2 * style.Rem,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _label = new TextBlock
            {
                Text = ThinkingText,
                FontSize = font,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(ThinkingInk),
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _row = new Border
            {
                Background = new SolidColorBrush(ThinkingBackdrop),
                BorderBrush = new SolidColorBrush(ThinkingBorder),
                BorderThickness = new Thickness(1),
                // 站点徽章是 999px 的胶囊。
                CornerRadius = new CornerRadius(style.SquareCorners ? 0 : 999),
                Padding = new Thickness(0.25 * style.Rem, 0.08 * style.Rem, 0.36 * style.Rem, 0.08 * style.Rem),
                HorizontalAlignment = HorizontalAlignment.Left,
                Visibility = Visibility.Collapsed,
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 0.22 * style.Rem,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { _whale, _label },
                },
            };
            // 建的时候可能还没进树（pending 早于气泡落屏）：等它 Loaded 再把帧动画点起来。
            _row.Loaded += (_, _) =>
            {
                if (_row.Visibility == Visibility.Visible)
                    StartWhale();
            };
        }

        internal FrameworkElement Root => _row;

        /// <summary>淡出结束、可以真正收起了（画布的回收扫描来问）。</summary>
        internal bool CanCollapse => _collapseAt > 0 && Environment.TickCount64 >= _collapseAt;

        /// <summary>当前挂的文字（日志/对账用）。</summary>
        internal string Text => _label.Text;

        /// <summary>鲸尾播到第几帧（0 起）：停的时候 > 0 就说明帧表真的跑过。</summary>
        internal int CurrentFrame => _frame;

        /// <summary>亮起来（已经在亮就只换文案，每秒刷新走这条）。</summary>
        internal void Show(string text)
        {
            if (text.Length > 0)
                _label.Text = text;
            _collapseAt = 0;

            if (_row.Visibility == Visibility.Visible)
            {
                StartWhale();
                return;
            }

            _row.Visibility = Visibility.Visible;
            Animate(incoming: true);
            StartWhale();
        }

        /// <summary>撤掉：先 180ms 淡出，帧动画立刻停。</summary>
        internal void Hide()
        {
            StopWhale();
            if (_row.Visibility != Visibility.Visible)
                return;
            Animate(incoming: false);
            _collapseAt = Environment.TickCount64 + (long)FadeMs + 20;
        }

        /// <summary>淡出结束：真正收起，把透明度/位移复位，下次进来还是从 0 开始。</summary>
        internal void Collapse()
        {
            _collapseAt = 0;
            _row.Visibility = Visibility.Collapsed;
            _row.Opacity = 1;
            try
            {
                Visual visual = ElementCompositionPreview.GetElementVisual(_row);
                visual.StopAnimation("Opacity");
                visual.StopAnimation("Offset");
                visual.Offset = Vector3.Zero;
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException)
            {
                _ = error;
            }
        }

        /// <summary>进场：透明度 0→1 ＋ 往上收 3px，180ms（站点 <c>danmaku-activity-enter</c>）。</summary>
        private void Animate(bool incoming)
        {
            try
            {
                Visual visual = ElementCompositionPreview.GetElementVisual(_row);
                Compositor compositor = visual.Compositor;

                var fade = compositor.CreateScalarKeyFrameAnimation();
                fade.InsertKeyFrame(0f, incoming ? 0f : 1f);
                fade.InsertKeyFrame(1f, incoming ? 1f : 0f);
                fade.Duration = TimeSpan.FromMilliseconds(FadeMs);
                visual.StartAnimation("Opacity", fade);

                if (incoming)
                {
                    var slide = compositor.CreateVector3KeyFrameAnimation();
                    slide.InsertKeyFrame(0f, new Vector3(0f, 3f, 0f));
                    slide.InsertKeyFrame(1f, Vector3.Zero);
                    slide.Duration = TimeSpan.FromMilliseconds(FadeMs);
                    visual.StartAnimation("Offset", slide);
                }
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException)
            {
                // 还没进树：先把状态摆对，等 Loaded 再补动画。
                _row.Opacity = incoming ? 1 : 0;
            }
        }

        private void StartWhale()
        {
            ImageSource[]? frames = WhaleFrames();
            if (frames is null || frames.Length == 0)
            {
                // 没有素材目录（插件被拆开拷贝过）：只剩文字，不编假动画。
                _whale.Visibility = Visibility.Collapsed;
                return;
            }

            _whale.Visibility = Visibility.Visible;
            _whale.Source ??= frames[0];
            if (_timer is not null)
                return;

            DispatcherQueue? queue = _row.DispatcherQueue;
            if (queue is null)
                return;

            var timer = queue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(FrameIntervalMs);
            timer.IsRepeating = true;
            _tick = (_, _) =>
            {
                ImageSource[]? current = _whaleFrames;
                if (current is null || current.Length == 0)
                    return;
                _frame = (_frame + 1) % current.Length;
                _whale.Source = current[_frame];
            };
            timer.Tick += _tick;
            timer.Start();
            _timer = timer;
        }

        private void StopWhale()
        {
            if (_timer is not null)
            {
                try
                {
                    _timer.Stop();
                    if (_tick is not null)
                        _timer.Tick -= _tick;
                }
                catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
                {
                    // 调度器跟着窗口走了。
                    _ = error;
                }
                _timer = null;
                _tick = null;
            }

            _frame = 0;
            if (_whaleFrames is { Length: > 0 } frames)
                _whale.Source = frames[0];
        }

        /// <summary>帧数（日志里报一句：0 = 素材没就位）。</summary>
        internal static int FrameTotal => WhaleFrames()?.Length ?? 0;

        /// <summary>
        /// 预载 60 张帧图（一次性，之后全局复用）。素材目录按插件程序集位置算：
        /// <c>&lt;launcher&gt;/plugins/com.launcher.danmaku/assets/whale/whale_001.png …</c>。
        /// </summary>
        private static ImageSource[]? WhaleFrames()
        {
            if (_whaleFramesTried)
                return _whaleFrames;
            _whaleFramesTried = true;

            try
            {
                string? directory = Path.GetDirectoryName(typeof(DanmakuChip).Assembly.Location);
                if (directory is null)
                    return null;

                string path = Path.Combine(directory, "assets", "whale");
                if (!Directory.Exists(path))
                    return null;

                string[] files = Directory.GetFiles(path, "whale_*.png");
                if (files.Length == 0)
                    return null;
                Array.Sort(files, StringComparer.Ordinal);

                var frames = new ImageSource[files.Length];
                for (int index = 0; index < files.Length; index++)
                    frames[index] = new BitmapImage(new Uri(files[index]));
                _whaleFrames = frames;
                return frames;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                              or UriFormatException or System.Security.SecurityException)
            {
                return null;
            }
        }
    }

    /// <summary>时间：月-日 时:分，Asia/Shanghai，24 小时制（<c>assets/danmaku.js:65-67</c>）。</summary>
    private static string FormatTime(string createdAt)
    {
        if (!DateTimeOffset.TryParse(createdAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
                out DateTimeOffset when))
            return string.Empty;
        // China Standard Time 就是固定 UTC+8，不随夏令时变。
        return when.ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    }
}
