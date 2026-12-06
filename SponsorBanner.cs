using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace LumaView {
public sealed class SponsorItem {
    public string id { get; set; }
    public bool enabled { get; set; }
    public string lang { get; set; }
    public string badgeKo { get; set; }
    public string badgeEn { get; set; }
    public string titleKo { get; set; }
    public string titleEn { get; set; }
    public string bodyKo { get; set; }
    public string bodyEn { get; set; }
    public string ctaKo { get; set; }
    public string ctaEn { get; set; }
    public string imageUrl { get; set; }
    public string clickUrl { get; set; }
    public int weight { get; set; }
    public string startDate { get; set; }
    public string endDate { get; set; }

    internal string Badge(string language) { return PickText(language, badgeKo, badgeEn, language == "en" ? "SPONSOR" : "안내"); }
    internal string Title(string language) { return PickText(language, titleKo, titleEn, ""); }
    internal string Body(string language) { return PickText(language, bodyKo, bodyEn, ""); }
    internal string Cta(string language) { return PickText(language, ctaKo, ctaEn, language == "en" ? "Learn more →" : "자세히 보기 →"); }
    static string PickText(string language, string ko, string en, string fallback) {
        string primary = language == "en" ? en : ko;
        string secondary = language == "en" ? ko : en;
        if (!String.IsNullOrWhiteSpace(primary)) return primary.Trim();
        if (!String.IsNullOrWhiteSpace(secondary)) return secondary.Trim();
        return fallback;
    }
}

public sealed class SponsorFeed {
    public int schema { get; set; }
    public bool enabled { get; set; }
    public int refreshHours { get; set; }
    public int rotateSeconds { get; set; }
    public string homepageUrl { get; set; }
    public SponsorItem[] banners { get; set; }
}

static class SponsorService {
    internal const int MaxJsonBytes = 65536;
    internal const int MaxImageBytes = 524288;
    internal static string FeedUrl = "https://raw.githubusercontent.com/trackk81/LumaView/main/docs/banners.json";
    internal static string FallbackFeedUrl = "https://dollview.refboard.org/banners.json";
    internal static string DefaultHomepageUrl = "https://dollview.refboard.org/";
    internal static string CacheDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LumaView", "Banners");
    internal static string ActiveHomepageUrl = DefaultHomepageUrl;

    static readonly HttpClient client = CreateClient();
    static HttpClient CreateClient() {
        try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; } catch { }
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DollView/" + AppUpdater.CurrentVersion);
        return http;
    }

    internal static bool IsSafeHttpsUrl(string url) {
        if (String.IsNullOrWhiteSpace(url)) return false;
        Uri uri;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out uri)) return false;
        if (!String.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (String.IsNullOrWhiteSpace(uri.Host) || uri.IsLoopback) return false;
        if (!String.IsNullOrEmpty(uri.UserInfo)) return false;
        return uri.HostNameType == UriHostNameType.Dns;
    }

    internal static bool OpenSafeUrl(string url) {
        if (!IsSafeHttpsUrl(url)) return false;
        try {
            Process.Start(new ProcessStartInfo(url.Trim()) { UseShellExecute = true });
            return true;
        } catch {
            return false;
        }
    }

    internal static SponsorFeed ParseFeed(string json) {
        if (String.IsNullOrWhiteSpace(json) || Encoding.UTF8.GetByteCount(json) > MaxJsonBytes) return null;
        try {
            var feed = new JavaScriptSerializer { MaxJsonLength = MaxJsonBytes }.Deserialize<SponsorFeed>(json);
            if (feed == null) return null;
            if (IsSafeHttpsUrl(feed.homepageUrl)) ActiveHomepageUrl = feed.homepageUrl.Trim();
            return feed;
        } catch {
            return null;
        }
    }

    static bool TryParseDate(string text, out DateTime date) {
        date = DateTime.MinValue;
        if (String.IsNullOrWhiteSpace(text)) return false;
        return DateTime.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    internal static SponsorItem[] FilterActive(SponsorFeed feed, string language, DateTime utcNow) {
        if (feed == null || !feed.enabled || feed.banners == null || feed.banners.Length == 0)
            return new SponsorItem[0];
        string lang = String.Equals(language, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "ko";
        DateTime today = utcNow.Date;
        var list = new List<SponsorItem>();
        foreach (var item in feed.banners) {
            if (item == null || !item.enabled) continue;
            if (!IsSafeHttpsUrl(item.clickUrl)) continue;
            if (!String.IsNullOrWhiteSpace(item.imageUrl) && !IsSafeHttpsUrl(item.imageUrl)) continue;
            string itemLang = (item.lang ?? "").Trim().ToLowerInvariant();
            if (itemLang.Length > 0 && itemLang != "all" && itemLang != lang) continue;
            DateTime bound;
            if (!String.IsNullOrWhiteSpace(item.startDate)) {
                if (!TryParseDate(item.startDate, out bound) || today < bound.Date) continue;
            }
            if (!String.IsNullOrWhiteSpace(item.endDate)) {
                if (!TryParseDate(item.endDate, out bound) || today > bound.Date) continue;
            }
            bool hasText = !String.IsNullOrWhiteSpace(item.Title(lang));
            bool hasImage = IsSafeHttpsUrl(item.imageUrl);
            if (!hasText && !hasImage) continue;
            list.Add(item);
        }
        return list.ToArray();
    }

    internal static int SelectWeightedIndex(SponsorItem[] items, Random rng) {
        if (items == null || items.Length == 0) return -1;
        if (items.Length == 1) return 0;
        long total = 0;
        for (int i = 0; i < items.Length; i++) total += Math.Max(1, items[i].weight);
        long pick = (long)(rng.NextDouble() * total);
        long acc = 0;
        for (int i = 0; i < items.Length; i++) {
            acc += Math.Max(1, items[i].weight);
            if (pick < acc) return i;
        }
        return items.Length - 1;
    }

    static string CacheJsonPath() { return Path.Combine(CacheDirectory, "banners.json"); }

    static string HashKey(string text) {
        using (var sha = SHA256.Create()) {
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
            var sb = new StringBuilder(16);
            for (int i = 0; i < 8; i++) sb.Append(hash[i].ToString("x2"));
            return sb.ToString();
        }
    }

    static async Task<byte[]> DownloadBytesCappedAsync(string url, int maxBytes, CancellationToken ct) {
        if (!IsSafeHttpsUrl(url)) return null;
        using (var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false)) {
            if (!response.IsSuccessStatusCode) return null;
            if (response.Content.Headers.ContentLength.HasValue && response.Content.Headers.ContentLength.Value > maxBytes)
                return null;
            using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var ms = new MemoryStream()) {
                var buf = new byte[8192];
                int total = 0, read;
                while ((read = await stream.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false)) > 0) {
                    total += read;
                    if (total > maxBytes) return null;
                    ms.Write(buf, 0, read);
                }
                return ms.ToArray();
            }
        }
    }

    static void WriteCacheAtomic(string path, byte[] bytes) {
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            try {
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            } finally {
                if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
            }
        } catch { }
    }

    internal static async Task<SponsorFeed> LoadFeedAsync(CancellationToken ct) {
        string cachePath = CacheJsonPath();
        SponsorFeed cached = null;
        DateTime cachedUtc = DateTime.MinValue;
        try {
            if (File.Exists(cachePath)) {
                var fi = new FileInfo(cachePath);
                if (fi.Length > 0 && fi.Length <= MaxJsonBytes) {
                    cachedUtc = fi.LastWriteTimeUtc;
                    cached = ParseFeed(File.ReadAllText(cachePath, Encoding.UTF8));
                }
            }
        } catch { cached = null; }

        int ttlHours = cached != null && cached.refreshHours > 0 ? Math.Max(1, Math.Min(72, cached.refreshHours)) : 6;
        if (cached != null && (DateTime.UtcNow - cachedUtc) < TimeSpan.FromHours(ttlHours))
            return cached;

        foreach (string url in new[] { FeedUrl, FallbackFeedUrl }) {
            if (!IsSafeHttpsUrl(url)) continue;
            try {
                byte[] bytes = await DownloadBytesCappedAsync(url, MaxJsonBytes, ct).ConfigureAwait(false);
                if (bytes == null || bytes.Length == 0) continue;
                string json = Encoding.UTF8.GetString(bytes);
                var parsed = ParseFeed(json);
                if (parsed != null) {
                    WriteCacheAtomic(cachePath, bytes);
                    return parsed;
                }
            } catch (OperationCanceledException) { return cached; }
            catch { }
        }
        // Offline fallback: reuse recent cache up to 7 days, otherwise keep hidden cleanly.
        if (cached != null && (DateTime.UtcNow - cachedUtc) <= TimeSpan.FromDays(7))
            return cached;
        return null;
    }

    static Bitmap DecodeDetachedBanner(byte[] bytes) {
        using (var ms = new MemoryStream(bytes))
        using (var img = Image.FromStream(ms, true, true)) {
            int maxW = 480, maxH = 260;
            double scale = Math.Min(1.0, Math.Min((double)maxW / Math.Max(1, img.Width), (double)maxH / Math.Max(1, img.Height)));
            int w = Math.Max(1, (int)Math.Round(img.Width * scale));
            int h = Math.Max(1, (int)Math.Round(img.Height * scale));
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            try {
                using (var g = Graphics.FromImage(bmp)) {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.DrawImage(img, 0, 0, w, h);
                }
                return bmp;
            } catch {
                bmp.Dispose();
                throw;
            }
        }
    }

    internal static async Task<Bitmap> LoadBannerImageAsync(string imageUrl, CancellationToken ct) {
        if (!IsSafeHttpsUrl(imageUrl)) return null;
        string path = Path.Combine(CacheDirectory, "img-" + HashKey(imageUrl.Trim()) + ".bin");
        try {
            if (File.Exists(path)) {
                var fi = new FileInfo(path);
                if (fi.Length > 0 && fi.Length <= MaxImageBytes && (DateTime.UtcNow - fi.LastWriteTimeUtc) <= TimeSpan.FromDays(7)) {
                    return DecodeDetachedBanner(File.ReadAllBytes(path));
                }
            }
        } catch { }
        try {
            byte[] bytes = await DownloadBytesCappedAsync(imageUrl.Trim(), MaxImageBytes, ct).ConfigureAwait(false);
            if (bytes == null || bytes.Length == 0) return null;
            var bmp = DecodeDetachedBanner(bytes);
            WriteCacheAtomic(path, bytes);
            return bmp;
        } catch {
            return null;
        }
    }
}

sealed class SponsorBannerCard : Control {
    readonly System.Windows.Forms.Timer rotateTimer = new System.Windows.Forms.Timer();
    readonly ToolTip tip = new ToolTip();
    SponsorFeed feed;
    SponsorItem[] activeItems = new SponsorItem[0];
    int currentIndex = -1;
    Bitmap bannerImage;
    int imageVersion;
    bool dismissed, hovering, hoverClose, suppressedBySize;
    Rectangle closeRect, cardRect;

    internal bool HasActiveBanner { get { return !dismissed && currentIndex >= 0 && currentIndex < activeItems.Length; } }
    internal SponsorItem CurrentItem { get { return HasActiveBanner ? activeItems[currentIndex] : null; } }

    public SponsorBannerCard() {
        Name = "sponsorBannerCard";
        Dock = DockStyle.Bottom;
        Visible = false;
        DoubleBuffered = true;
        TabStop = false;
        Cursor = Cursors.Hand;
        Font = new Font("Segoe UI", 9f);
        rotateTimer.Tick += delegate { AdvanceBanner(); };
    }

    internal void ApplyFeed(SponsorFeed loadedFeed, Random rng = null) {
        feed = loadedFeed;
        dismissed = false;
        RebuildActiveList(rng ?? new Random());
    }

    internal void RefreshPresentation() {
        if (feed == null) { UpdateVisibility(); return; }
        RebuildActiveList(new Random(), preserveCurrentId: true);
        Invalidate();
    }

    internal void UpdateContainerFit(int containerHeight) {
        int needed = Math.Max(92, Height);
        bool suppress = containerHeight > 0 && containerHeight < needed + 180;
        if (suppressedBySize != suppress) {
            suppressedBySize = suppress;
            UpdateVisibility();
        }
    }

    internal void SetPaused(bool paused) {
        if (paused) rotateTimer.Stop();
        else UpdateRotateTimer();
    }

    void RebuildActiveList(Random rng, bool preserveCurrentId = false) {
        string prevId = preserveCurrentId && CurrentItem != null ? CurrentItem.id : null;
        activeItems = SponsorService.FilterActive(feed, Ui.Language, DateTime.UtcNow);
        if (activeItems.Length == 0) {
            currentIndex = -1;
            SwapImage(null);
            rotateTimer.Stop();
            UpdateVisibility();
            return;
        }
        int nextIndex = -1;
        if (!String.IsNullOrEmpty(prevId)) {
            for (int i = 0; i < activeItems.Length; i++) {
                if (String.Equals(activeItems[i].id, prevId, StringComparison.OrdinalIgnoreCase)) { nextIndex = i; break; }
            }
        }
        if (nextIndex < 0) nextIndex = SponsorService.SelectWeightedIndex(activeItems, rng);
        SelectIndex(nextIndex);
        UpdateRotateTimer();
    }

    void UpdateRotateTimer() {
        if (feed != null && feed.rotateSeconds >= 30 && activeItems.Length > 1 && Visible && !dismissed) {
            rotateTimer.Interval = Math.Min(3600, feed.rotateSeconds) * 1000;
            rotateTimer.Start();
        } else {
            rotateTimer.Stop();
        }
    }

    void AdvanceBanner() {
        if (!Visible || dismissed || activeItems.Length < 2) return;
        SelectIndex((currentIndex + 1) % activeItems.Length);
    }

    async void SelectIndex(int index) {
        currentIndex = index;
        var item = CurrentItem;
        SwapImage(null);
        UpdateLayoutMetrics();
        UpdateVisibility();
        if (item == null) return;
        AccessibleName = item.Badge(Ui.Language) + " — " + item.Title(Ui.Language);
        tip.SetToolTip(this, item.clickUrl);
        if (SponsorService.IsSafeHttpsUrl(item.imageUrl)) {
            int ver = ++imageVersion;
            var bmp = await SponsorService.LoadBannerImageAsync(item.imageUrl, CancellationToken.None);
            if (IsDisposed || ver != imageVersion || !ReferenceEquals(CurrentItem, item)) {
                if (bmp != null) bmp.Dispose();
                return;
            }
            SwapImage(bmp);
            UpdateLayoutMetrics();
            if (Parent != null) UpdateContainerFit(Parent.ClientSize.Height);
            Invalidate();
        }
    }

    void SwapImage(Bitmap next) {
        var old = bannerImage;
        bannerImage = next;
        if (old != null) old.Dispose();
    }

    void UpdateVisibility() {
        bool show = HasActiveBanner && !suppressedBySize;
        if (Visible != show) Visible = show;
        if (show) UpdateRotateTimer(); else rotateTimer.Stop();
        Invalidate();
    }

    protected override void OnSizeChanged(EventArgs e) {
        base.OnSizeChanged(e);
        if (HasActiveBanner) UpdateLayoutMetrics();
    }

    protected override void OnFontChanged(EventArgs e) {
        base.OnFontChanged(e);
        if (HasActiveBanner) UpdateLayoutMetrics();
    }

    void UpdateLayoutMetrics() {
        var item = CurrentItem;
        if (item == null) return;
        float dpi = Math.Max(1f, DeviceDpi / 96f);
        int topGap = (int)Math.Round(10 * dpi);
        int pad = (int)Math.Round(10 * dpi);
        int w = Math.Max(140, Width);
        int innerW = Math.Max(80, w - pad * 2);

        int y = topGap + pad;
        int headerH = Math.Max(18, (int)Math.Round(20 * dpi));
        y += headerH + (int)Math.Round(6 * dpi);

        if (bannerImage != null) {
            int maxImgH = (int)Math.Round(106 * dpi);
            int imgH = Math.Min(maxImgH, Math.Max(48, (int)Math.Round((double)innerW * bannerImage.Height / Math.Max(1, bannerImage.Width))));
            y += imgH + (int)Math.Round(8 * dpi);
        }

        string title = item.Title(Ui.Language);
        string body = item.Body(Ui.Language);
        string cta = item.Cta(Ui.Language);
        using (var fTitle = new Font("Malgun Gothic", 9.0f, FontStyle.Bold))
        using (var fBody = new Font("Malgun Gothic", 8.25f, FontStyle.Regular))
        using (var fCta = new Font("Malgun Gothic", 8.25f, FontStyle.Bold)) {
            if (title.Length > 0) {
                int th = MeasureWrapped(title, fTitle, innerW, 2);
                y += th + (int)Math.Round(4 * dpi);
            }
            if (body.Length > 0) {
                int bh = MeasureWrapped(body, fBody, innerW, 2);
                y += bh + (int)Math.Round(6 * dpi);
            }
            int ch = Math.Max(16, TextRenderer.MeasureText(cta, fCta, new Size(innerW, 40), TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Height);
            y += ch + pad;
        }
        int desired = Math.Max((int)Math.Round(96 * dpi), Math.Min((int)Math.Round(260 * dpi), y));
        if (Height != desired) Height = desired;
    }

    static int MeasureWrapped(string text, Font font, int width, int maxLines) {
        var sz = TextRenderer.MeasureText(text, font, new Size(Math.Max(20, width), int.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl);
        int lineH = Math.Max(14, font.Height + 2);
        return Math.Min(sz.Height + 2, lineH * maxLines);
    }

    protected override void OnMouseMove(MouseEventArgs e) {
        base.OnMouseMove(e);
        bool overCard = cardRect.Contains(e.Location);
        bool overClose = closeRect.Contains(e.Location);
        if (hovering != overCard || hoverClose != overClose) {
            hovering = overCard;
            hoverClose = overClose;
            Cursor = (overCard || overClose) ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e) {
        base.OnMouseLeave(e);
        if (hovering || hoverClose) {
            hovering = hoverClose = false;
            Invalidate();
        }
    }

    protected override void OnMouseClick(MouseEventArgs e) {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left) return;
        if (closeRect.Contains(e.Location)) {
            dismissed = true;
            hovering = hoverClose = false;
            UpdateVisibility();
            return;
        }
        var item = CurrentItem;
        if (item != null && cardRect.Contains(e.Location)) {
            SponsorService.OpenSafeUrl(item.clickUrl);
        }
    }

    protected override void OnPaint(PaintEventArgs e) {
        var g = e.Graphics;
        Color parentBg = Parent != null ? Parent.BackColor : Ui.Background;
        g.Clear(parentBg);
        var item = CurrentItem;
        if (item == null || Width < 60 || Height < 40) return;

        float dpi = Math.Max(1f, DeviceDpi / 96f);
        int topGap = (int)Math.Round(10 * dpi);
        int pad = (int)Math.Round(10 * dpi);
        cardRect = new Rectangle(0, topGap, Math.Max(1, Width - 1), Math.Max(1, Height - topGap - 1));
        var cardF = new RectangleF(cardRect.X + 0.5f, cardRect.Y + 0.5f, Math.Max(1, cardRect.Width - 1), Math.Max(1, cardRect.Height - 1));

        g.SmoothingMode = SmoothingMode.AntiAlias;
        Color fillColor = hovering && !hoverClose ? ModernUi.Blend(Ui.Foreground, Ui.Surface, 0.055f) : Ui.Surface;
        Color borderColor = hovering && !hoverClose ? ModernUi.Blend(ModernUi.Accent, Ui.Border, 0.6f) : Ui.Border;
        using (var path = ModernUi.Rounded(cardF, 8f * dpi))
        using (var fill = new SolidBrush(fillColor))
        using (var border = new Pen(borderColor, 1f)) {
            g.FillPath(fill, path);
            g.DrawPath(border, path);
        }

        int x = cardRect.X + pad;
        int y = cardRect.Y + pad;
        int innerW = Math.Max(40, cardRect.Width - pad * 2);

        // Header row: badge pill on left, quiet dismiss X on right
        int closeSize = Math.Max(18, (int)Math.Round(18 * dpi));
        closeRect = new Rectangle(cardRect.Right - pad - closeSize, y, closeSize, closeSize);
        if (hoverClose) {
            using (var cPath = ModernUi.Rounded(closeRect, closeSize / 2f))
            using (var cBrush = new SolidBrush(ModernUi.Blend(Ui.Foreground, Ui.Surface, 0.14f)))
                g.FillPath(cBrush, cPath);
        }
        float xInset = closeSize * 0.30f;
        using (var xPen = new Pen(hoverClose ? Ui.Foreground : ModernUi.Muted, Math.Max(1.3f, 1.4f * dpi)) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
            g.DrawLine(xPen, closeRect.Left + xInset, closeRect.Top + xInset, closeRect.Right - xInset, closeRect.Bottom - xInset);
            g.DrawLine(xPen, closeRect.Right - xInset, closeRect.Top + xInset, closeRect.Left + xInset, closeRect.Bottom - xInset);
        }

        string badge = item.Badge(Ui.Language);
        using (var fBadge = new Font("Malgun Gothic", 7.5f, FontStyle.Bold)) {
            var bSz = TextRenderer.MeasureText(badge, fBadge, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            int bw = Math.Min(innerW - closeSize - 6, bSz.Width + (int)Math.Round(10 * dpi));
            int bh = Math.Max(18, bSz.Height + (int)Math.Round(4 * dpi));
            var badgeRect = new Rectangle(x, y, Math.Max(20, bw), bh);
            using (var bPath = ModernUi.Rounded(badgeRect, 4f * dpi))
            using (var bFill = new SolidBrush(ModernUi.Blend(ModernUi.Accent, Ui.Surface, 0.18f)))
                g.FillPath(bFill, bPath);
            TextRenderer.DrawText(g, badge, fBadge, badgeRect, ModernUi.Accent,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            y += Math.Max(closeSize, bh) + (int)Math.Round(6 * dpi);
        }

        // Optional banner graphic
        if (bannerImage != null) {
            int maxImgH = (int)Math.Round(106 * dpi);
            int imgH = Math.Min(maxImgH, Math.Max(48, (int)Math.Round((double)innerW * bannerImage.Height / Math.Max(1, bannerImage.Width))));
            var imgRect = new Rectangle(x, y, innerW, imgH);
            var saved = g.Save();
            try {
                using (var clipPath = ModernUi.Rounded(imgRect, 6f * dpi)) {
                    g.SetClip(clipPath);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(bannerImage, imgRect);
                }
            } finally { g.Restore(saved); }
            y += imgH + (int)Math.Round(8 * dpi);
        }

        string title = item.Title(Ui.Language);
        string body = item.Body(Ui.Language);
        string cta = item.Cta(Ui.Language);
        using (var fTitle = new Font("Malgun Gothic", 9.0f, FontStyle.Bold))
        using (var fBody = new Font("Malgun Gothic", 8.25f, FontStyle.Regular))
        using (var fCta = new Font("Malgun Gothic", 8.25f, FontStyle.Bold)) {
            if (title.Length > 0) {
                int th = MeasureWrapped(title, fTitle, innerW, 2);
                TextRenderer.DrawText(g, title, fTitle, new Rectangle(x, y, innerW, th), Ui.Foreground,
                    TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl);
                y += th + (int)Math.Round(4 * dpi);
            }
            if (body.Length > 0) {
                int bh = MeasureWrapped(body, fBody, innerW, 2);
                TextRenderer.DrawText(g, body, fBody, new Rectangle(x, y, innerW, bh), ModernUi.Muted,
                    TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl);
                y += bh + (int)Math.Round(6 * dpi);
            }
            int ctaH = Math.Max(16, cardRect.Bottom - pad - y);
            if (ctaH > 8) {
                TextRenderer.DrawText(g, cta, fCta, new Rectangle(x, y, innerW, ctaH), ModernUi.Accent,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            }
        }
    }

    protected override void Dispose(bool disposing) {
        if (disposing) {
            rotateTimer.Stop();
            rotateTimer.Dispose();
            tip.Dispose();
            SwapImage(null);
        }
        base.Dispose(disposing);
    }
}
}
