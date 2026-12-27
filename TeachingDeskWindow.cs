using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Web.WebView2.Core;

namespace SETBoard;

/// <summary>
/// 作业讲解台全屏页面：离线 HTML 单文件应用承载于本地虚拟域（localStorage 可持久化）。
/// 页面之上叠加 <see cref="TeachingDeskOverlay"/> 批注层；「移动」工具把页面平移量直接交给页面，
/// 与批注画布共用同一视图偏移，页面与笔迹严格同步、不会漂移。
/// </summary>
public sealed class TeachingDeskWindow : Window
{
    private const string VirtualHost = "teachingdesk.setboard.local";
    private const string EntryFile = "index.html";
    private const string PageBackground = "#F2F4F7";

    private readonly TeachingWebView _browser;
    private readonly Border _statusOverlay;
    private TeachingDeskOverlay? _overlay;

    public TeachingDeskWindow()
    {
        Title = "作业讲解台";
        WindowDecorations = WindowDecorations.None;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Background = new SolidColorBrush(Color.Parse(PageBackground));
        FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");

        var pageFile = ExtractPage();
        _statusOverlay = new Border
        {
            Background = Background,
            Padding = new Thickness(32),
            Child = new TextBlock
            {
                Text = "正在加载作业讲解台…",
                FontSize = 14,
                Foreground = new SolidColorBrush(Color.Parse("#5B6B7D")),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };

        _browser = new TeachingWebView(
            Path.GetDirectoryName(pageFile)!,
            $"https://{VirtualHost}/{EntryFile}",
            () => _statusOverlay.IsVisible = false,
            OnBrowserError);

        var host = new Grid();
        host.Children.Add(_browser);
        host.Children.Add(_statusOverlay);
        Content = host;
    }

    /// <summary>把内嵌的 HTML 释放到本地目录，供 WebView2 通过虚拟主机访问。</summary>
    private static string ExtractPage()
    {
        var folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SETBoard", "TeachingDesk");
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, EntryFile);
        using var source = AssetLoader.Open(new Uri("avares://SETBoard/Assets/TeachingDesk/index.html"));
        using var output = File.Create(target);
        source.CopyTo(output);
        return target;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen is null) return;

        var area = screen.Bounds;
        Position = new PixelPoint(area.X, area.Y);
        Width = area.Width / screen.Scaling;
        Height = area.Height / screen.Scaling;

        // 等页面窗口完成首帧布局后再挂上批注层，批注层作为本窗口的从属窗口始终压在页面之上
        Dispatcher.UIThread.Post(ShowOverlay, DispatcherPriority.Loaded);
    }

    private void ShowOverlay()
    {
        if (!IsVisible || _overlay is not null) return;
        _overlay = new TeachingDeskOverlay();
        _overlay.ViewportChanged += (_, viewport) => _browser.SetPageViewport(viewport);
        _overlay.BackToBoardRequested += (_, _) => Close();
        _overlay.Closed += (_, _) => _overlay = null;
        _overlay.Show(this);
        _overlay.Activate();
    }

    protected override void OnClosed(EventArgs e)
    {
        _overlay?.Close();
        _overlay = null;
        base.OnClosed(e);
    }

    private void OnBrowserError(Exception exception)
    {
        _statusOverlay.IsVisible = true;
        _statusOverlay.Child = new StackPanel
        {
            Spacing = 12,
            MaxWidth = 460,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = "作业讲解台暂时无法在应用内打开",
                    FontSize = 17,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = new SolidColorBrush(Color.Parse("#1F2D3D")),
                    HorizontalAlignment = HorizontalAlignment.Center,
                },
                new TextBlock
                {
                    Text = $"请确认系统已安装 Microsoft Edge WebView2 运行时。\n\n{exception.Message}",
                    FontSize = 13,
                    Foreground = new SolidColorBrush(Color.Parse("#5B6B7D")),
                    TextWrapping = TextWrapping.Wrap,
                },
            },
        };
    }

    /// <summary>Avalonia 与 Win32 WebView2 之间的轻量宿主，支持页面整体平移。</summary>
    private sealed class TeachingWebView : NativeControlHost
    {
        private const int WsChild = 0x40000000;
        private const int WsVisible = 0x10000000;
        private const int WsClipChildren = 0x02000000;
        private const string DictHost = "dict.setboard.local";

        private readonly string _folder;
        private readonly string _url;
        private readonly Action _onReady;
        private readonly Action<Exception> _onError;
        private static readonly HttpClient DictHttp = CreateDictHttp();

        private CoreWebView2Environment? _environment;
        private CoreWebView2Controller? _controller;
        private IntPtr _hwnd;
        private IntPtr _parentHwnd;
        private bool _initializing;

        private static HttpClient CreateDictHttp()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            client.DefaultRequestHeaders.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://dict.youdao.com/");
            return client;
        }

        private TeachingPageViewport _pendingViewport;
        private TeachingPageViewport _lastSentViewport = new(new Vector(double.NaN, double.NaN), double.NaN);
        private bool _viewportSending;

        public TeachingWebView(string folder, string url, Action onReady, Action<Exception> onError)
        {
            _folder = folder;
            _url = url;
            _onReady = onReady;
            _onError = onError;
            LayoutUpdated += (_, _) => UpdateBounds();
        }

        /// <summary>把画布整体视图变换（平移 + 缩放，DIP = CSS px）应用到页面；始终传绝对值，避免增量累计误差。</summary>
        public void SetPageViewport(TeachingPageViewport viewport)
        {
            _pendingViewport = viewport;
            _ = FlushViewportAsync();
        }

        private async Task FlushViewportAsync()
        {
            if (_viewportSending || _controller is null) return;
            _viewportSending = true;
            try
            {
                while (_controller is not null && !_pendingViewport.Equals(_lastSentViewport))
                {
                    var viewport = _pendingViewport;
                    _lastSentViewport = viewport;
                    string x = viewport.Translation.X.ToString("0.######", CultureInfo.InvariantCulture);
                    string y = viewport.Translation.Y.ToString("0.######", CultureInfo.InvariantCulture);
                    string scale = viewport.Scale.ToString("0.######", CultureInfo.InvariantCulture);
                    await _controller.CoreWebView2.ExecuteScriptAsync(
                        $"window.__deskView && window.__deskView({x},{y},{scale})");
                }
            }
            catch
            {
                // WebView2 尚未就绪或页面正在导航：忽略，导航完成后会重新应用当前视图
            }
            finally
            {
                _viewportSending = false;
                if (_controller is not null && !_pendingViewport.Equals(_lastSentViewport))
                    _ = FlushViewportAsync();
            }
        }

        protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
        {
            _parentHwnd = parent.Handle;
            _hwnd = CreateWindowEx(0, "Static", string.Empty, WsChild | WsVisible | WsClipChildren,
                0, 0, 100, 100, _parentHwnd, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero)
                throw new InvalidOperationException("无法创建作业讲解台浏览器窗口。");

            _ = InitializeAsync();
            return new PlatformHandle(_hwnd, "HWND");
        }

        protected override void DestroyNativeControlCore(IPlatformHandle control)
        {
            _controller?.Close();
            _controller = null;
            if (_hwnd != IntPtr.Zero)
            {
                DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
        }

        private async Task InitializeAsync()
        {
            if (_initializing) return;
            _initializing = true;
            try
            {
                var userDataFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "SETBoard", "WebView2");
                Directory.CreateDirectory(userDataFolder);
                var environment = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
                _environment = environment;
                _controller = await environment.CreateCoreWebView2ControllerAsync(_hwnd);
                _controller.IsVisible = true;
                UpdateBounds();
                var core = _controller.CoreWebView2;
                core.SetVirtualHostNameToFolderMapping(VirtualHost, _folder, CoreWebView2HostResourceAccessKind.Allow);
                core.Settings.AreDefaultContextMenusEnabled = true;
                // 本地代理：https://dict.setboard.local/dict?w=单词 → 有道词典（返回中文释义 / 音标 / 双语例句，规避跨域与虚拟目录映射限制）
                core.AddWebResourceRequestedFilter(
                    $"https://{DictHost}/dict*",
                    CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += OnWebResourceRequested;
                core.NewWindowRequested += (_, args) =>
                {
                    args.Handled = true;
                    if (!string.IsNullOrEmpty(args.Uri))
                        Process.Start(new ProcessStartInfo { FileName = args.Uri, UseShellExecute = true });
                };
                core.NavigationCompleted += (_, args) =>
                {
                    if (args.IsSuccess)
                    {
                        _lastSentViewport = new TeachingPageViewport(new Vector(double.NaN, double.NaN), double.NaN);
                        _ = FlushViewportAsync(); // 重新应用当前平移 / 缩放
                        _onReady();
                    }
                    else
                    {
                        _onError(new InvalidOperationException($"页面加载失败（{args.WebErrorStatus}）。"));
                    }
                };
                core.Navigate(_url);
            }
            catch (Exception ex)
            {
                _onError(ex);
            }
        }

        private async void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs args)
        {
            if (!Uri.TryCreate(args.Request.Uri, UriKind.Absolute, out var uri) ||
                !uri.Host.Equals(DictHost, StringComparison.OrdinalIgnoreCase) ||
                !uri.AbsolutePath.Equals("/dict", StringComparison.OrdinalIgnoreCase))
                return;

            CoreWebView2Deferral? deferral = null;
            try
            {
                deferral = args.GetDeferral();
                string word = "";
                foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = pair.Split('=', 2);
                    if (kv.Length == 2 && kv[0].Equals("w", StringComparison.OrdinalIgnoreCase))
                        word = Uri.UnescapeDataString(kv[1].Replace('+', ' ')).Trim();
                }

                if (string.IsNullOrEmpty(word) || word.Length > 64)
                {
                    RespondDict(args, 400, "{\"error\":\"invalid word\"}");
                    return;
                }

                var json = await FetchYoudaoChineseAsync(word);
                if (json is null)
                    RespondDict(args, 404, "{\"error\":\"not found\"}");
                else
                    RespondDict(args, 200, json);
            }
            catch (Exception ex)
            {
                try { RespondDict(args, 502, JsonSerializer.Serialize(new { error = ex.Message })); } catch { }
            }
            finally
            {
                deferral?.Complete();
            }
        }

        private void RespondDict(CoreWebView2WebResourceRequestedEventArgs args, int status, string json)
        {
            if (_environment is null) return;
            var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            string reason = status switch
            {
                200 => "OK",
                400 => "Bad Request",
                404 => "Not Found",
                _ => "Error",
            };
            args.Response = _environment.CreateWebResourceResponse(
                stream, status, reason,
                "Content-Type: application/json; charset=utf-8\r\nAccess-Control-Allow-Origin: *\r\nCache-Control: no-store");
        }

        /// <summary>抓取有道词典 JSON 并整理为轻量结构：{ word, ipa, zh:[中文释义], examples:[{en,zh}] }。</summary>
        private static async Task<string?> FetchYoudaoChineseAsync(string word)
        {
            var url = "https://dict.youdao.com/jsonapi?q=" + Uri.EscapeDataString(word);
            using var response = await DictHttp.GetAsync(url);
            if (!response.IsSuccessStatusCode) return null;

            await using var stream = await response.Content.ReadAsStreamAsync();
            using var doc = await JsonDocument.ParseAsync(stream);
            var root = doc.RootElement;

            string ipa = "";
            var zh = new List<string>();

            if (root.TryGetProperty("ec", out var ec) &&
                ec.TryGetProperty("word", out var words) &&
                words.ValueKind == JsonValueKind.Array)
            {
                foreach (var w in words.EnumerateArray())
                {
                    if (string.IsNullOrEmpty(ipa))
                    {
                        if (TryString(w, "usphone", out var us) && !string.IsNullOrWhiteSpace(us))
                            ipa = "/" + us.Trim('/') + "/";
                        else if (TryString(w, "ukphone", out var uk) && !string.IsNullOrWhiteSpace(uk))
                            ipa = "/" + uk.Trim('/') + "/";
                    }

                    if (!w.TryGetProperty("trs", out var trs) || trs.ValueKind != JsonValueKind.Array) continue;
                    foreach (var tr in trs.EnumerateArray())
                    {
                        if (!tr.TryGetProperty("tr", out var trArr) || trArr.ValueKind != JsonValueKind.Array) continue;
                        foreach (var item in trArr.EnumerateArray())
                        {
                            if (!item.TryGetProperty("l", out var l) ||
                                !l.TryGetProperty("i", out var iArr) ||
                                iArr.ValueKind != JsonValueKind.Array) continue;
                            foreach (var line in iArr.EnumerateArray())
                            {
                                if (line.ValueKind != JsonValueKind.String) continue;
                                var text = line.GetString()?.Trim();
                                if (!string.IsNullOrEmpty(text) && !zh.Contains(text)) zh.Add(text);
                            }
                        }
                    }
                    if (zh.Count >= 8) break;
                }
            }

            var examples = new List<object>();
            if (root.TryGetProperty("blng_sents_part", out var bl) &&
                bl.TryGetProperty("sentence-pair", out var pairs) &&
                pairs.ValueKind == JsonValueKind.Array)
            {
                foreach (var pair in pairs.EnumerateArray())
                {
                    if (examples.Count >= 2) break;
                    if (TryString(pair, "sentence", out var en) &&
                        TryString(pair, "sentence-translation", out var tr) &&
                        !string.IsNullOrWhiteSpace(en) && !string.IsNullOrWhiteSpace(tr))
                        examples.Add(new { en = en.Trim(), zh = tr.Trim() });
                }
            }

            if (zh.Count == 0) return null;
            return JsonSerializer.Serialize(new { word, ipa, zh, examples });
        }

        private static bool TryString(JsonElement element, string property, out string value)
        {
            value = "";
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var v))
                return false;
            if (v.ValueKind == JsonValueKind.String)
            {
                value = v.GetString() ?? "";
                return true;
            }
            if (v.ValueKind == JsonValueKind.Array && v.GetArrayLength() > 0 && v[0].ValueKind == JsonValueKind.String)
            {
                value = v[0].GetString() ?? "";
                return true;
            }
            return false;
        }

        private void UpdateBounds()
        {
            if (_hwnd == IntPtr.Zero || _parentHwnd == IntPtr.Zero) return;
            if (!GetClientRect(_parentHwnd, out var parentRect)) return;
            MoveWindow(_hwnd, 0, 0, parentRect.Right, parentRect.Bottom, true);
            if (_controller is not null && GetClientRect(_hwnd, out var rect))
                _controller.Bounds = rect;
        }

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName,
            int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu,
            IntPtr instance, IntPtr param);

        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool MoveWindow(IntPtr hwnd, int x, int y, int width, int height, bool repaint);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hwnd, out System.Drawing.Rectangle rect);
    }
}