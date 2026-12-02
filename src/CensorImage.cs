// 违禁词打码：粘贴/打开图片 → Windows 自带 OCR → 命中 GitHub 中文敏感词库的文字自动打码。
// 用 .NET Framework 4 自带的 csc 编译（C# 5 语法），见 build.cmd。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

static class Cfg
{
    public const string AppName = "违禁词打码";
    public const string Repo = "konsheng/Sensitive-lexicon";
    public const string RepoDir = "Vocabulary";
    public static readonly string DataDir = Path.Combine(
        Environment.GetEnvironmentVariable("APPDATA") ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "CensorImage");
    public static readonly string LexDir = Path.Combine(DataDir, "lexicon");
    public static readonly string CustomFile = Path.Combine(DataDir, "自定义词.txt");
    public static readonly string WhiteFile = Path.Combine(DataDir, "白名单.txt");
    public static readonly string SettingsFile = Path.Combine(DataDir, "settings.ini");
    public const int MaxWordLen = 40;

    // 分组 -> 词库文件。仓库里新增、未列出的文件归到"综合"
    public static readonly string[] GroupNames = { "涉政", "色情", "暴恐", "广告", "民生", "综合" };
    public static readonly Dictionary<string, string[]> Groups = new Dictionary<string, string[]>
    {
        { "涉政", new[] { "政治类型", "反动词库", "贪腐词库", "COVID-19词库" } },
        { "色情", new[] { "色情类型", "色情词库" } },
        { "暴恐", new[] { "暴恐词库", "涉枪涉爆" } },
        { "广告", new[] { "广告类型", "非法网址" } },
        { "民生", new[] { "民生词库" } },
        { "综合", new[] { "零时-Tencent", "网易前端过滤敏感词库", "补充词库", "其他词库", "新思想启蒙", "GFW补充词库" } },
    };
    public static readonly string[] DefaultGroups = { "涉政" };
    // GFW补充词库含"信息""办理"等常用词，误伤多，分组开启后也默认不用
    public static readonly string[] DefaultDisabledFiles = { "GFW补充词库" };
    public static readonly string[] DefaultWhitelist = {
        "联系", "电话", "联系电话", "地址", "办理", "信息", "弟子", "高潮", "伊朗",
        "导弹", "升天", "八九", "微信", "日本", "美国", "台湾" };
    public static readonly string[] Styles = { "马赛克", "黑块", "模糊" };

    public static string GroupOf(string file)
    {
        foreach (var kv in Groups)
            if (Array.IndexOf(kv.Value, file) >= 0) return kv.Key;
        return "综合";
    }
}

// ------------------------------------------------------------------ 设置
class Settings
{
    public string Style = "马赛克";
    public int MinLen = 2;
    public List<string> Groups = new List<string>(Cfg.DefaultGroups);
    public List<string> DisabledFiles = new List<string>(Cfg.DefaultDisabledFiles);

    public static Settings Load()
    {
        var s = new Settings();
        try
        {
            if (!File.Exists(Cfg.SettingsFile)) return s;
            foreach (var line in File.ReadAllLines(Cfg.SettingsFile, Encoding.UTF8))
            {
                int i = line.IndexOf('=');
                if (i <= 0) continue;
                string k = line.Substring(0, i).Trim(), v = line.Substring(i + 1).Trim();
                if (k == "style" && Array.IndexOf(Cfg.Styles, v) >= 0) s.Style = v;
                else if (k == "min_len") { int n; if (int.TryParse(v, out n)) s.MinLen = Math.Max(1, n); }
                else if (k == "groups") s.Groups = Split(v);
                else if (k == "disabled_files") s.DisabledFiles = Split(v);
            }
        }
        catch { }
        return s;
    }

    static List<string> Split(string v)
    {
        return v.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Cfg.DataDir);
            File.WriteAllText(Cfg.SettingsFile,
                "style=" + Style + "\r\nmin_len=" + MinLen + "\r\ngroups=" + string.Join(",", Groups) +
                "\r\ndisabled_files=" + string.Join(",", DisabledFiles) + "\r\n", new UTF8Encoding(false));
        }
        catch { }
    }
}

// ------------------------------------------------------------------ 词库
class Hit
{
    public int Line, S, E;
    public string Label, Src;
    public Hit(int line, int s, int e, string label, string src) { Line = line; S = s; E = e; Label = label; Src = src; }
}

class Lexicon
{
    public Dictionary<string, string> Words = new Dictionary<string, string>(); // 词 -> 来源词库
    public List<KeyValuePair<string[], string>> Combos = new List<KeyValuePair<string[], string>>(); // A+B+C 组合词
    public int MaxLen = 1;
    public int Count { get { return Words.Count + Combos.Count; } }

    public static string Norm(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
            if (!char.IsWhiteSpace(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    public static List<string> ReadWords(string path)
    {
        var list = new List<string>();
        if (!File.Exists(path)) return list;
        foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
        {
            var l = raw.Trim();
            if (l.Length == 0 || l[0] == '#') continue;
            var w = Norm(l);
            if (w.Length > 0 && w.Length <= Cfg.MaxWordLen) list.Add(w);
        }
        return list;
    }

    public void Build(IEnumerable<string> files, int minLen)
    {
        var words = new Dictionary<string, string>();
        var combos = new Dictionary<string, string>();
        var white = new HashSet<string>(ReadWords(Cfg.WhiteFile));
        Action<string, string, bool> add = (w, src, force) =>
        {
            if (w.IndexOf('+') >= 0)
            {
                var parts = w.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 1) { if (!combos.ContainsKey(w)) combos[w] = src; return; }
                w = parts.Length == 1 ? parts[0] : "";
            }
            if (w.Length == 0) return;
            // 去掉过短的词和短纯数字（如 "500"），它们误伤太多
            bool shortDigits = w.Length < 5 && w.All(char.IsDigit);
            if (force) words[w] = src;
            else if (w.Length >= minLen && !shortDigits && !words.ContainsKey(w)) words[w] = src;
        };
        foreach (var f in files)
            foreach (var w in ReadWords(Path.Combine(Cfg.LexDir, f + ".txt"))) add(w, f, false);
        foreach (var w in ReadWords(Cfg.CustomFile)) add(w, "自定义", true); // 自定义词不受最短长度限制
        foreach (var w in white) words.Remove(w);
        Words = words;
        Combos = combos.Where(kv => !white.Contains(kv.Key))
            .Select(kv => new KeyValuePair<string[], string>(
                kv.Key.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries), kv.Value)).ToList();
        MaxLen = words.Count == 0 ? 1 : words.Keys.Max(k => k.Length);
    }

    /// 在一行（已去空白、小写）里找命中；同一起点取最长，被更长命中包含的短命中去掉。
    public List<Hit> Find(int line, string text)
    {
        var hits = new List<Hit>();
        int n = text.Length;
        for (int i = 0; i < n; i++)
        {
            for (int L = Math.Min(MaxLen, n - i); L > 0; L--)
            {
                string sub = text.Substring(i, L);
                string src;
                if (Words.TryGetValue(sub, out src)) { hits.Add(new Hit(line, i, i + L, sub, src)); break; }
            }
        }
        var kept = new List<Hit>();
        foreach (var h in hits.OrderBy(h => h.S).ThenByDescending(h => h.E - h.S))
            if (!kept.Any(k => k.S <= h.S && h.E <= k.E)) kept.Add(h);
        return kept;
    }

    /// 组合词：各部分都在同一行出现才算命中，返回每个部分的位置。
    public List<Hit> FindCombos(int line, string text)
    {
        var res = new List<Hit>();
        foreach (var c in Combos)
        {
            var locs = new List<Hit>();
            bool all = true;
            foreach (var p in c.Key)
            {
                int i = text.IndexOf(p, StringComparison.Ordinal);
                if (i < 0) { all = false; break; }
                while (i >= 0)
                {
                    locs.Add(new Hit(line, i, i + p.Length, p + "（组合：" + string.Join("+", c.Key) + "）", c.Value));
                    i = text.IndexOf(p, i + 1, StringComparison.Ordinal);
                }
            }
            if (all) res.AddRange(locs);
        }
        return res;
    }
}

static class LexStore
{
    /// 首次运行：把内置词库快照解压到数据目录，并生成自定义词/白名单文件。
    public static void Ensure()
    {
        Directory.CreateDirectory(Cfg.LexDir);
        if (!Directory.GetFiles(Cfg.LexDir, "*.txt").Any())
        {
            using (var rs = typeof(LexStore).Assembly.GetManifestResourceStream("lexicon.gz"))
            using (var gz = new GZipStream(rs, CompressionMode.Decompress))
            using (var sr = new StreamReader(gz, Encoding.UTF8))
            {
                foreach (var part in sr.ReadToEnd().Split('\x01'))
                {
                    int nl = part.IndexOf('\n');
                    if (nl <= 0) continue;
                    File.WriteAllText(Path.Combine(Cfg.LexDir, part.Substring(0, nl) + ".txt"),
                        part.Substring(nl + 1), new UTF8Encoding(false));
                }
            }
        }
        if (!File.Exists(Cfg.CustomFile))
            File.WriteAllText(Cfg.CustomFile, "# 自定义违禁词，每行一个，# 开头为注释\r\n", new UTF8Encoding(false));
        if (!File.Exists(Cfg.WhiteFile))
            File.WriteAllText(Cfg.WhiteFile, "# 白名单：这里的词不会被打码，每行一个。下面是词库里误伤较多的常用词\r\n" +
                string.Join("\r\n", Cfg.DefaultWhitelist) + "\r\n", new UTF8Encoding(false));
    }

    public static List<string> Files()
    {
        return Directory.GetFiles(Cfg.LexDir, "*.txt").Select(Path.GetFileNameWithoutExtension)
            .OrderBy(x => x, StringComparer.Ordinal).ToList();
    }

    static byte[] Get(string url)
    {
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.UserAgent = "censor-image-tool";
        req.Timeout = 30000;
        req.ReadWriteTimeout = 30000;
        using (var resp = req.GetResponse())
        using (var s = resp.GetResponseStream())
        using (var ms = new MemoryStream())
        {
            s.CopyTo(ms);
            return ms.ToArray();
        }
    }

    /// 从 GitHub 下载全部词库，raw 失败的文件改走 jsDelivr 镜像。返回成功数。
    public static int Download(Action<string> say)
    {
        ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
        List<string> names;
        try
        {
            string json = Encoding.UTF8.GetString(Get("https://api.github.com/repos/" + Cfg.Repo + "/contents/" + Cfg.RepoDir));
            names = Regex.Matches(json, "\"name\"\\s*:\\s*\"([^\"]+?\\.txt)\"").Cast<Match>()
                .Select(m => Regex.Unescape(m.Groups[1].Value)).Distinct().ToList();
        }
        catch { names = Files().Select(f => f + ".txt").ToList(); }
        int ok = 0, i = 0;
        foreach (var name in names)
        {
            i++;
            say("下载词库 " + i + "/" + names.Count + "：" + name);
            string q = Uri.EscapeDataString(name);
            foreach (var url in new[] {
                "https://raw.githubusercontent.com/" + Cfg.Repo + "/main/" + Cfg.RepoDir + "/" + q,
                "https://cdn.jsdelivr.net/gh/" + Cfg.Repo + "@main/" + Cfg.RepoDir + "/" + q })
            {
                try
                {
                    var data = Get(url);
                    string text = new UTF8Encoding(false, true).GetString(data); // 非 UTF-8 会抛异常
                    File.WriteAllText(Path.Combine(Cfg.LexDir, name), text, new UTF8Encoding(false));
                    ok++;
                    break;
                }
                catch { }
            }
        }
        return ok;
    }
}

// ------------------------------------------------------------------ OCR
class OcrLine
{
    public string Text;
    public List<RectangleF> Boxes = new List<RectangleF>(); // 每个字一个框，原图坐标
}

static class Ocr
{
    static global::Windows.Media.Ocr.OcrEngine engine;

    static T Wait<T>(global::Windows.Foundation.IAsyncOperation<T> op)
    {
        while (op.Status == global::Windows.Foundation.AsyncStatus.Started) Thread.Sleep(5);
        if (op.Status != global::Windows.Foundation.AsyncStatus.Completed)
            throw new Exception("OCR 失败：" + op.ErrorCode);
        return op.GetResults();
    }

    public static string Init()
    {
        var lang = new global::Windows.Globalization.Language("zh-Hans-CN");
        if (global::Windows.Media.Ocr.OcrEngine.IsLanguageSupported(lang))
            engine = global::Windows.Media.Ocr.OcrEngine.TryCreateFromLanguage(lang);
        if (engine == null)
        {
            engine = global::Windows.Media.Ocr.OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine == null) throw new Exception("系统没有可用的 OCR 语言包。");
            return "未安装中文 OCR，当前用 " + engine.RecognizerLanguage.DisplayName +
                   "。安装方法：设置 → 时间和语言 → 语言和区域 → 中文(简体) → 语言选项 → 光学字符识别。";
        }
        return null;
    }

    public static List<OcrLine> Run(Bitmap src)
    {
        // 小图放大 2 倍再识别，小字的识别率明显更好；超过 OCR 上限的大图缩小
        int maxDim = (int)global::Windows.Media.Ocr.OcrEngine.MaxImageDimension;
        int big = Math.Max(src.Width, src.Height);
        double f = big < 1600 ? 2.0 : 1.0;
        if (big * f > maxDim) f = (double)maxDim / big;
        int w = Math.Max(1, (int)(src.Width * f)), h = Math.Max(1, (int)(src.Height * f));

        byte[] px;
        using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                // 双线性放大：双三次会产生锐化描边，Windows OCR 容易把字拆错
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(src, new Rectangle(0, 0, w, h));
            }
            var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            px = new byte[w * h * 4];
            for (int y = 0; y < h; y++) Marshal.Copy(bd.Scan0 + y * bd.Stride, px, y * w * 4, w * 4);
            bmp.UnlockBits(bd);
        }
        var dw = new global::Windows.Storage.Streams.DataWriter();
        dw.WriteBytes(px);
        var sb = global::Windows.Graphics.Imaging.SoftwareBitmap.CreateCopyFromBuffer(dw.DetachBuffer(),
            global::Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, w, h);
        var r = Wait(engine.RecognizeAsync(sb));

        var lines = new List<OcrLine>();
        foreach (var line in r.Lines)
        {
            var ol = new OcrLine();
            var text = new StringBuilder();
            foreach (var word in line.Words)
            {
                string t = Lexicon.Norm(word.Text);
                if (t.Length == 0) continue;
                var b = word.BoundingRect;
                // 英文/数字整词一个框，按字符数平分给每个字符
                double cw = b.Width / t.Length;
                for (int i = 0; i < t.Length; i++)
                {
                    text.Append(t[i]);
                    ol.Boxes.Add(new RectangleF((float)((b.X + cw * i) / f), (float)(b.Y / f),
                        (float)(cw / f), (float)(b.Height / f)));
                }
            }
            ol.Text = text.ToString();
            if (ol.Text.Length > 0) lines.Add(ol);
        }
        return lines;
    }
}

// ------------------------------------------------------------------ 打码
static class Masker
{
    public static Bitmap Apply(Bitmap src, IEnumerable<RectangleF> boxes, string style)
    {
        var outp = new Bitmap(src);
        using (var g = Graphics.FromImage(outp))
        {
            foreach (var bf in boxes)
            {
                var r = Rectangle.Intersect(Rectangle.FromLTRB((int)Math.Floor(bf.Left), (int)Math.Floor(bf.Top),
                    (int)Math.Ceiling(bf.Right), (int)Math.Ceiling(bf.Bottom)), new Rectangle(0, 0, src.Width, src.Height));
                if (r.Width < 2 || r.Height < 2) continue;
                if (style == "黑块") { g.FillRectangle(Brushes.Black, r); continue; }
                int block = style == "模糊" ? Math.Max(4, r.Height / 3) : Math.Max(6, r.Height / 4);
                int sw = Math.Max(1, r.Width / block), sh = Math.Max(1, r.Height / block);
                using (var small = new Bitmap(sw, sh, PixelFormat.Format32bppArgb))
                {
                    using (var gs = Graphics.FromImage(small))
                    {
                        gs.InterpolationMode = InterpolationMode.HighQualityBilinear;
                        gs.DrawImage(src, new Rectangle(0, 0, sw, sh), r, GraphicsUnit.Pixel);
                    }
                    var oldI = g.InterpolationMode; var oldP = g.PixelOffsetMode;
                    g.InterpolationMode = style == "模糊" ? InterpolationMode.HighQualityBicubic : InterpolationMode.NearestNeighbor;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    using (var ia = new ImageAttributes())
                    {
                        ia.SetWrapMode(WrapMode.TileFlipXY); // 避免边缘发虚
                        g.DrawImage(small, r, 0, 0, sw, sh, GraphicsUnit.Pixel, ia);
                    }
                    g.InterpolationMode = oldI; g.PixelOffsetMode = oldP;
                }
            }
        }
        return outp;
    }
}

// ------------------------------------------------------------------ 界面
class MaskItem
{
    public string Label;
    public List<RectangleF> Boxes = new List<RectangleF>();
    public bool Manual;
    public bool On = true;
    public override string ToString() { return (Manual ? "[手动] " : "") + Label; }
}

class Canvas : Panel
{
    public Canvas() { DoubleBuffered = true; ResizeRedraw = true; BackColor = Color.FromArgb(43, 43, 43); }
}

class MainForm : Form
{
    readonly Settings settings = Settings.Load();
    readonly Lexicon lex = new Lexicon();
    bool ocrReady, busy;
    Bitmap src, result;
    string srcName = "image";
    List<OcrLine> ocrLines = new List<OcrLine>();
    readonly List<MaskItem> items = new List<MaskItem>();
    float scale = 1; PointF offset;
    Point? dragStart; Point dragNow;
    bool suppressCheck;

    Canvas canvas;
    CheckedListBox list;
    ToolStripStatusLabel status;
    ComboBox styleBox;
    NumericUpDown minLenBox;
    CheckBox showOrig;
    readonly Dictionary<string, CheckBox> groupBoxes = new Dictionary<string, CheckBox>();
    float dpi = 1;

    public MainForm()
    {
        Text = Cfg.AppName;
        Font = new Font("Microsoft YaHei UI", 9F);
        using (var g = CreateGraphics()) dpi = g.DpiX / 96f;
        Size = new Size((int)(1200 * dpi), (int)(780 * dpi));
        MinimumSize = new Size((int)(800 * dpi), (int)(500 * dpi));
        StartPosition = FormStartPosition.CenterScreen;
        AllowDrop = true;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        BuildUi();
        DragEnter += OnDragEnter;
        DragDrop += OnDragDrop;
        Shown += delegate { RunBg(InitBg, "加载词库和 OCR…"); };
    }

    // ---------------- UI
    Button Btn(Control parent, string text, EventHandler click)
    {
        var b = new Button { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(4, 1, 4, 1) };
        b.Click += click;
        parent.Controls.Add(b);
        return b;
    }

    Label Lbl(Control parent, string text)
    {
        var l = new Label { Text = text, AutoSize = true, Margin = new Padding(6, 8, 2, 0) };
        parent.Controls.Add(l);
        return l;
    }

    FlowLayoutPanel Row()
    {
        return new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Padding = new Padding(4, 3, 4, 0) };
    }

    void BuildUi()
    {
        var row1 = Row();
        Btn(row1, "打开图片 Ctrl+O", delegate { OpenFile(); });
        Btn(row1, "粘贴 Ctrl+V", delegate { Paste(); });
        Btn(row1, "复制结果 Ctrl+C", delegate { CopyResult(); });
        Btn(row1, "保存 Ctrl+S", delegate { SaveResult(); });
        Lbl(row1, "  打码方式");
        styleBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = (int)(80 * dpi), Margin = new Padding(3, 4, 3, 0) };
        styleBox.Items.AddRange(Cfg.Styles);
        styleBox.SelectedItem = settings.Style;
        styleBox.SelectedIndexChanged += delegate { settings.Style = (string)styleBox.SelectedItem; settings.Save(); Render(); };
        row1.Controls.Add(styleBox);
        Lbl(row1, "最短词长");
        minLenBox = new NumericUpDown { Minimum = 1, Maximum = 6, Value = Math.Min(6, settings.MinLen), Width = (int)(45 * dpi), Margin = new Padding(3, 4, 3, 0) };
        minLenBox.ValueChanged += delegate { settings.MinLen = (int)minLenBox.Value; settings.Save(); Rematch(); };
        row1.Controls.Add(minLenBox);
        Btn(row1, "重新识别", delegate { Reprocess(); });

        var row2 = Row();
        Lbl(row2, "检测分组");
        foreach (var gname in Cfg.GroupNames)
        {
            var cb = new CheckBox { Text = gname, AutoSize = true, Checked = settings.Groups.Contains(gname), Margin = new Padding(4, 6, 2, 0) };
            cb.CheckedChanged += delegate { OnGroupsChanged(); };
            groupBoxes[gname] = cb;
            row2.Controls.Add(cb);
        }
        Btn(row2, "细分词库…", delegate { PickFiles(); });
        Lbl(row2, " ");
        Btn(row2, "更新词库", delegate { UpdateLexicon(); });
        Btn(row2, "自定义词", delegate { OpenText(Cfg.CustomFile); });
        Btn(row2, "白名单", delegate { OpenText(Cfg.WhiteFile); });

        var split = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel2 };
        canvas = new Canvas { Dock = DockStyle.Fill, Cursor = Cursors.Cross, AllowDrop = true };
        canvas.Paint += OnCanvasPaint;
        canvas.MouseDown += OnMouseDown;
        canvas.MouseMove += OnMouseMove;
        canvas.MouseUp += OnMouseUp;
        canvas.DragEnter += OnDragEnter;
        canvas.DragDrop += OnDragDrop;
        split.Panel1.Controls.Add(canvas);

        var side = split.Panel2;
        side.Padding = new Padding(6);
        list = new CheckedListBox { Dock = DockStyle.Fill, IntegralHeight = false, HorizontalScrollbar = true };
        list.ItemCheck += OnItemCheck;
        list.SelectedIndexChanged += delegate { canvas.Invalidate(); };
        list.KeyDown += (s, e) => { if (e.KeyCode == Keys.Delete) DeleteSelected(); };
        var tip = new Label { Text = "打码区域：点选定位，再点一次或按空格切换；Delete 删手动框", Dock = DockStyle.Top, AutoSize = false, Height = (int)(36 * dpi) };
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true };
        Btn(bottom, "全选", delegate { SetAll(true); });
        Btn(bottom, "全不选", delegate { SetAll(false); });
        showOrig = new CheckBox { Text = "看原图", AutoSize = true, Margin = new Padding(6, 6, 0, 0) };
        showOrig.CheckedChanged += delegate { canvas.Invalidate(); };
        bottom.Controls.Add(showOrig);
        var hint = new Label { Text = "在图上拖动鼠标可手动加框", AutoSize = true, ForeColor = Color.Gray, Margin = new Padding(3, 6, 0, 0) };
        bottom.Controls.Add(hint);
        side.Controls.Add(list);
        side.Controls.Add(tip);
        side.Controls.Add(bottom);

        var ss = new StatusStrip();
        status = new ToolStripStatusLabel { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
        ss.Items.Add(status);

        Controls.Add(split);
        Controls.Add(row2);
        Controls.Add(row1);
        Controls.Add(ss);
        Load += delegate
        {
            split.SplitterDistance = Math.Max(100, split.Width - (int)(360 * dpi));
        };
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.V)) { Paste(); return true; }
        if (keyData == (Keys.Control | Keys.O)) { OpenFile(); return true; }
        if (keyData == (Keys.Control | Keys.S)) { SaveResult(); return true; }
        if (keyData == (Keys.Control | Keys.C)) { CopyResult(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    void Say(string s)
    {
        if (InvokeRequired) BeginInvoke(new Action(() => status.Text = s));
        else status.Text = s;
    }

    // ---------------- 后台任务
    void RunBg(Func<Action> work, string msg)
    {
        if (busy) return;
        busy = true;
        Say(msg);
        ThreadPool.QueueUserWorkItem(delegate
        {
            Action done = null; string err = null;
            try { done = work(); }
            catch (Exception ex) { err = ex.Message; }
            BeginInvoke(new Action(() =>
            {
                busy = false;
                if (err != null) { Say("出错：" + err); MessageBox.Show(this, err, Cfg.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error); }
                else if (done != null) done();
            }));
        });
    }

    Action InitBg()
    {
        LexStore.Ensure();
        lex.Build(EnabledFiles(), settings.MinLen);
        string warn = Ocr.Init();
        return () =>
        {
            ocrReady = true;
            Say("就绪：已启用 " + lex.Count + " 个违禁词。粘贴截图 (Ctrl+V)、打开或拖入图片。");
            if (warn != null) MessageBox.Show(this, warn, Cfg.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            if (src != null) Reprocess();
        };
    }

    List<string> EnabledFiles()
    {
        return LexStore.Files().Where(f => settings.Groups.Contains(Cfg.GroupOf(f)) && !settings.DisabledFiles.Contains(f)).ToList();
    }

    // ---------------- 输入
    void OpenFile()
    {
        using (var d = new OpenFileDialog { Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp|全部|*.*" })
            if (d.ShowDialog(this) == DialogResult.OK) LoadPath(d.FileName);
    }

    public void LoadPath(string path)
    {
        try
        {
            using (var ms = new MemoryStream(File.ReadAllBytes(path)))
            using (var img = Image.FromStream(ms))
                SetImage(img, Path.GetFileNameWithoutExtension(path));
        }
        catch (Exception ex) { MessageBox.Show(this, "无法打开图片：" + ex.Message, Cfg.AppName); }
    }

    void Paste()
    {
        try
        {
            if (Clipboard.ContainsImage())
            {
                using (var img = Clipboard.GetImage())
                    SetImage(img, "paste_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
            }
            else if (Clipboard.ContainsFileDropList() && Clipboard.GetFileDropList().Count > 0)
                LoadPath(Clipboard.GetFileDropList()[0]);
            else Say("剪贴板里没有图片");
        }
        catch (Exception ex) { Say("读取剪贴板失败：" + ex.Message); }
    }

    void OnDragEnter(object s, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy;
    }

    void OnDragDrop(object s, DragEventArgs e)
    {
        var files = e.Data.GetData(DataFormats.FileDrop) as string[];
        if (files != null && files.Length > 0) LoadPath(files[0]);
    }

    void SetImage(Image img, string name)
    {
        // 统一转成 32 位，透明部分垫白底
        var bmp = new Bitmap(img.Width, img.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.White);
            g.DrawImage(img, new Rectangle(0, 0, img.Width, img.Height));
        }
        if (src != null) src.Dispose();
        src = bmp;
        srcName = name;
        items.Clear();
        ocrLines = new List<OcrLine>();
        RefreshList();
        Render();
        Reprocess();
    }

    // ---------------- 识别与匹配
    void Reprocess()
    {
        if (src == null) return;
        if (!ocrReady || busy) { Say("还在加载，完成后会自动识别…"); return; }
        var img = src;
        var copy = new Bitmap(img); // 后台线程用副本，避免和界面绘制争用 GDI+ 对象
        var manual = items.Where(i => i.Manual).ToList();
        RunBg(() =>
        {
            var sw = Stopwatch.StartNew();
            List<OcrLine> lines;
            try { lines = Ocr.Run(copy); } finally { copy.Dispose(); }
            double dt = sw.Elapsed.TotalSeconds;
            return () =>
            {
                if (img != src) { Reprocess(); return; }
                lex.Build(EnabledFiles(), settings.MinLen); // 让刚改过的自定义词/白名单生效
                ocrLines = lines;
                items.Clear();
                items.AddRange(Match());
                items.AddRange(manual);
                RefreshList();
                Render();
                int hits = items.Count(i => !i.Manual);
                Say("识别 " + lines.Count + " 行文字，命中 " + hits + " 处（" + dt.ToString("0.00") + "s）。" +
                    (hits > 0 ? "已打码，Ctrl+C 复制 / Ctrl+S 保存。" : ""));
            };
        }, "正在识别文字…");
    }

    List<MaskItem> Match()
    {
        var hits = new List<Hit>();
        for (int li = 0; li < ocrLines.Count; li++) hits.AddRange(lex.Find(li, ocrLines[li].Text));
        for (int li = 0; li < ocrLines.Count; li++)
            foreach (var h in lex.FindCombos(li, ocrLines[li].Text))
                if (!hits.Any(o => o.Line == h.Line && o.S <= h.S && h.E <= o.E)) hits.Add(h);

        var res = new List<MaskItem>();
        foreach (var h in hits)
        {
            var line = ocrLines[h.Line];
            var bs = line.Boxes.Skip(h.S).Take(h.E - h.S).ToList();
            float x0 = bs.Min(b => b.Left), y0 = bs.Min(b => b.Top), x1 = bs.Max(b => b.Right), y1 = bs.Max(b => b.Bottom);
            float hh = y1 - y0, px = hh * 0.12f + 1, py = hh * 0.15f + 1;
            string srcLabel = h.Src == "自定义" ? h.Src : Cfg.GroupOf(h.Src) + "/" + h.Src;
            string ctx = line.Text.Substring(Math.Max(0, h.S - 4), Math.Min(line.Text.Length, h.E + 4) - Math.Max(0, h.S - 4));
            var it = new MaskItem { Label = h.Label + "  [" + srcLabel + "]  " + ctx };
            it.Boxes.Add(RectangleF.FromLTRB(x0 - px, y0 - py, x1 + px, y1 + py));
            res.Add(it);
        }
        return res;
    }

    void Rematch()
    {
        lex.Build(EnabledFiles(), settings.MinLen);
        if (ocrLines.Count == 0) { Say("已启用 " + lex.Count + " 个违禁词"); return; }
        var manual = items.Where(i => i.Manual).ToList();
        items.Clear();
        items.AddRange(Match());
        items.AddRange(manual);
        RefreshList();
        Render();
        Say("已启用 " + lex.Count + " 个违禁词，命中 " + (items.Count - manual.Count) + " 处");
    }

    // ---------------- 列表
    void RefreshList()
    {
        suppressCheck = true;
        int sel = list.SelectedIndex;
        list.BeginUpdate();
        list.Items.Clear();
        foreach (var it in items) list.Items.Add(it, it.On);
        list.EndUpdate();
        if (sel >= 0 && sel < items.Count) list.SelectedIndex = sel;
        suppressCheck = false;
    }

    void OnItemCheck(object s, ItemCheckEventArgs e)
    {
        if (suppressCheck || e.Index < 0 || e.Index >= items.Count) return;
        items[e.Index].On = e.NewValue == CheckState.Checked;
        BeginInvoke(new Action(Render));
    }

    void DeleteSelected()
    {
        int i = list.SelectedIndex;
        if (i >= 0 && items[i].Manual) { items.RemoveAt(i); RefreshList(); Render(); }
    }

    void SetAll(bool on)
    {
        foreach (var it in items) it.On = on;
        RefreshList();
        Render();
    }

    // ---------------- 绘制
    Bitmap ComputeResult()
    {
        if (src == null) return null;
        return Masker.Apply(src, items.Where(i => i.On).SelectMany(i => i.Boxes), settings.Style);
    }

    void Render()
    {
        if (result != null) result.Dispose();
        result = ComputeResult();
        canvas.Invalidate();
    }

    void OnCanvasPaint(object s, PaintEventArgs e)
    {
        var g = e.Graphics;
        if (src == null)
        {
            TextRenderer.DrawText(g, "Ctrl+V 粘贴截图，Ctrl+O 打开图片，或把图片拖进来", new Font(Font.FontFamily, 14f),
                canvas.ClientRectangle, Color.FromArgb(170, 170, 170), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }
        var img = showOrig.Checked || result == null ? src : result;
        int cw = Math.Max(1, canvas.ClientSize.Width), ch = Math.Max(1, canvas.ClientSize.Height);
        scale = Math.Min(1f, Math.Min((float)cw / img.Width, (float)ch / img.Height));
        float w = img.Width * scale, h = img.Height * scale;
        offset = new PointF((float)Math.Floor((cw - w) / 2), (float)Math.Floor((ch - h) / 2));
        g.InterpolationMode = scale < 1 ? InterpolationMode.HighQualityBicubic : InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.DrawImage(img, offset.X, offset.Y, w, h);
        g.PixelOffsetMode = PixelOffsetMode.Default;
        int sel = list.SelectedIndex;
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            var color = i == sel ? Color.FromArgb(255, 59, 48) : it.On ? Color.FromArgb(51, 170, 255) : Color.Gray;
            using (var pen = new Pen(color, i == sel ? 3 : 1))
            {
                if (!it.On) pen.DashStyle = DashStyle.Dash;
                foreach (var b in it.Boxes)
                    g.DrawRectangle(pen, offset.X + b.X * scale, offset.Y + b.Y * scale, b.Width * scale, b.Height * scale);
            }
        }
        if (dragStart.HasValue)
            using (var pen = new Pen(Color.Gold, 2))
                g.DrawRectangle(pen, RectFrom(dragStart.Value, dragNow));
    }

    static Rectangle RectFrom(Point a, Point b)
    {
        return Rectangle.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
    }

    PointF ToImage(Point p) { return new PointF((p.X - offset.X) / scale, (p.Y - offset.Y) / scale); }

    // ---------------- 手动框
    void OnMouseDown(object s, MouseEventArgs e)
    {
        if (src == null || e.Button != MouseButtons.Left) return;
        dragStart = e.Location; dragNow = e.Location;
    }

    void OnMouseMove(object s, MouseEventArgs e)
    {
        if (!dragStart.HasValue) return;
        dragNow = e.Location;
        canvas.Invalidate();
    }

    void OnMouseUp(object s, MouseEventArgs e)
    {
        if (!dragStart.HasValue) return;
        var r = RectFrom(dragStart.Value, e.Location);
        dragStart = null;
        if (r.Width < 4 || r.Height < 4)
        {
            var p = ToImage(e.Location);
            for (int i = items.Count - 1; i >= 0; i--)
                if (items[i].Boxes.Any(b => b.Contains(p))) { list.SelectedIndex = i; break; }
            canvas.Invalidate();
            return;
        }
        var a = ToImage(r.Location);
        var b2 = ToImage(new Point(r.Right, r.Bottom));
        var it = new MaskItem { Label = "框 " + (items.Count(x => x.Manual) + 1), Manual = true };
        it.Boxes.Add(RectangleF.FromLTRB(a.X, a.Y, b2.X, b2.Y));
        items.Add(it);
        RefreshList();
        Render();
    }

    // ---------------- 输出
    void CopyResult()
    {
        if (src == null) return;
        try
        {
            using (var r = ComputeResult()) Clipboard.SetImage(r);
            Say("已复制打码后的图片到剪贴板");
        }
        catch (Exception ex) { MessageBox.Show(this, "复制失败：" + ex.Message, Cfg.AppName); }
    }

    void SaveResult()
    {
        if (src == null) return;
        using (var d = new SaveFileDialog { Filter = "PNG|*.png|JPEG|*.jpg", FileName = srcName + "_打码.png" })
        {
            if (d.ShowDialog(this) != DialogResult.OK) return;
            using (var r = ComputeResult())
            {
                if (d.FileName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || d.FileName.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
                {
                    var enc = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
                    var ps = new EncoderParameters(1);
                    ps.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 95L);
                    r.Save(d.FileName, enc, ps);
                }
                else r.Save(d.FileName, ImageFormat.Png);
            }
            Say("已保存：" + d.FileName);
        }
    }

    // ---------------- 设置
    void OnGroupsChanged()
    {
        if (syncingGroups) return;
        settings.Groups = Cfg.GroupNames.Where(g => groupBoxes[g].Checked).ToList();
        settings.Save();
        if (ocrReady) Rematch();
    }

    void OpenText(string path)
    {
        try { Process.Start("notepad.exe", "\"" + path + "\""); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, Cfg.AppName); }
    }

    void PickFiles()
    {
        if (!ocrReady) return;
        var files = LexStore.Files();
        using (var dlg = new Form
        {
            Text = "细分词库", Font = Font, StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(10)
        })
        {
            var table = new TableLayoutPanel { AutoSize = true, ColumnCount = 3, Dock = DockStyle.Top };
            var gChecks = new Dictionary<string, CheckBox>();
            var fChecks = new Dictionary<string, CheckBox>();
            foreach (var gname in Cfg.GroupNames)
            {
                var gf = files.Where(f => Cfg.GroupOf(f) == gname).ToList();
                if (gf.Count == 0) continue;
                var col = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 18, 10) };
                var gc = new CheckBox { Text = gname, AutoSize = true, Checked = settings.Groups.Contains(gname), Font = new Font(Font, FontStyle.Bold) };
                gChecks[gname] = gc;
                col.Controls.Add(gc);
                foreach (var f in gf)
                {
                    int n = 0;
                    try { n = File.ReadLines(Path.Combine(Cfg.LexDir, f + ".txt")).Count(l => l.Trim().Length > 0); } catch { }
                    var fc = new CheckBox { Text = f + "（" + n + "）", AutoSize = true, Checked = !settings.DisabledFiles.Contains(f), Margin = new Padding(20, 2, 0, 0) };
                    fChecks[f] = fc;
                    col.Controls.Add(fc);
                }
                table.Controls.Add(col);
            }
            var note = new Label { Text = "分组勾选后才检测；组内取消勾选的文件不参与。设置会保存，下次启动沿用。", AutoSize = true, ForeColor = Color.Gray, Dock = DockStyle.Top, Padding = new Padding(0, 4, 0, 8) };
            var ok = new Button { Text = "确定", AutoSize = true, DialogResult = DialogResult.OK, Dock = DockStyle.Top };
            dlg.Controls.Add(ok);
            dlg.Controls.Add(note);
            dlg.Controls.Add(table);
            dlg.AcceptButton = ok;
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            settings.Groups = Cfg.GroupNames.Where(g => gChecks.ContainsKey(g) ? gChecks[g].Checked : settings.Groups.Contains(g)).ToList();
            settings.DisabledFiles = fChecks.Where(kv => !kv.Value.Checked).Select(kv => kv.Key).ToList();
            settings.Save();
            syncingGroups = true; // 同步工具栏勾选时不触发 OnGroupsChanged
            foreach (var kv in groupBoxes) kv.Value.Checked = settings.Groups.Contains(kv.Key);
            syncingGroups = false;
            Rematch();
        }
    }

    bool syncingGroups;

    void UpdateLexicon()
    {
        RunBg(() =>
        {
            int n = LexStore.Download(Say);
            return () => { Rematch(); Say("词库已更新：" + n + " 个文件，当前启用 " + lex.Count + " 个违禁词"); };
        }, "正在从 GitHub 下载词库…");
    }

    // ---------------- 入口
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    [STAThread]
    static void Main(string[] args)
    {
        try { SetProcessDPIAware(); } catch { }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        var f = new MainForm();
        if (args.Length > 0 && File.Exists(args[0])) f.Shown += delegate { f.LoadPath(args[0]); };
        Application.Run(f);
    }
}
