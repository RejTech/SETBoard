using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;

namespace SETBoard;

/// <summary>手机端读到的工作状态。</summary>
internal sealed record MobileState(string Mode, int Page, int Pages);

/// <summary>
/// 「班级联动」手机服务：一个极简 HTTP 服务，手机浏览器扫码后即可翻页、上传照片。
/// 启动放在后台线程，不参与应用启动路径，不拖慢主界面。
/// </summary>
internal sealed class MobileBridge : IDisposable
{
    private TcpListener? _listener;
    private readonly CancellationTokenSource _cts = new();

    public int Port { get; private set; }
    public string LanAddress { get; private set; } = "127.0.0.1";
    public string Url => $"http://{LanAddress}:{Port}/";
    public bool IsRunning => _listener is not null;

    /// <summary>读取当前模式与页码（在 UI 线程执行）。</summary>
    public Func<MobileState>? StateProvider { get; init; }

    /// <summary>翻页：-1 上一页，+1 下一页（在 UI 线程执行）。</summary>
    public Action<int>? Navigate { get; init; }

    /// <summary>手机上传的图片字节（在 UI 线程执行）。</summary>
    public Action<byte[]>? PhotoReceived { get; init; }

    /// <summary>在后台线程启动服务；失败时静默，不影响白板使用。</summary>
    public void StartInBackground()
    {
        Task.Run(() =>
        {
            try
            {
                Start();
            }
            catch
            {
                // 端口占用 / 网络异常：手机服务不可用，但不影响主程序
            }
        });
    }

    private void Start()
    {
        var listener = new TcpListener(IPAddress.Any, 0);
        listener.Start();
        _listener = listener;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        LanAddress = FindLanAddress();
        _ = AcceptLoopAsync();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(_cts.Token);
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            client.NoDelay = true;
            try
            {
                await using var stream = client.GetStream();
                var request = await ReadRequestAsync(stream, _cts.Token);
                if (request.Method is null) return;

                switch (request.Path)
                {
                    case "/":
                        await WriteResponseAsync(stream, 200, "text/html; charset=utf-8",
                            Encoding.UTF8.GetBytes(PageHtml), _cts.Token);
                        return;

                    case "/api/state":
                        await WriteStateAsync(stream);
                        return;

                    case "/api/prev":
                        InvokeNavigate(-1);
                        await WriteStateAsync(stream);
                        return;

                    case "/api/next":
                        InvokeNavigate(1);
                        await WriteStateAsync(stream);
                        return;

                    case "/api/photo":
                        if (request.Body.Length > 0)
                        {
                            var data = request.Body;
                            Dispatcher.UIThread.Post(() => PhotoReceived?.Invoke(data));
                            await WriteResponseAsync(stream, 200, "application/json; charset=utf-8",
                                Encoding.UTF8.GetBytes("{\"ok\":true}"), _cts.Token);
                        }
                        else
                        {
                            await WriteResponseAsync(stream, 400, "application/json; charset=utf-8",
                                Encoding.UTF8.GetBytes("{\"ok\":false}"), _cts.Token);
                        }
                        return;

                    default:
                        await WriteResponseAsync(stream, 404, "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes("Not Found"), _cts.Token);
                        return;
                }
            }
            catch
            {
                // 手机端断开 / 请求不完整：忽略
            }
        }
    }

    private MobileState ReadState()
    {
        if (StateProvider is null) return new MobileState("board", 1, 1);
        return Dispatcher.UIThread.Invoke(StateProvider);
    }

    private void InvokeNavigate(int delta) => Dispatcher.UIThread.Invoke(() => Navigate?.Invoke(delta));

    private async Task WriteStateAsync(NetworkStream stream)
    {
        var state = ReadState();
        var json = JsonSerializer.Serialize(new { mode = state.Mode, page = state.Page, pages = state.Pages });
        await WriteResponseAsync(stream, 200, "application/json; charset=utf-8",
            Encoding.UTF8.GetBytes(json), _cts.Token);
    }

    private static async Task<(string? Method, string Path, byte[] Body)> ReadRequestAsync(
        NetworkStream stream, CancellationToken token)
    {
        var header = new List<byte>(512);
        var one = new byte[1];
        int headerEnd = -1;

        while (header.Count < 64 * 1024)
        {
            int n = await stream.ReadAsync(one.AsMemory(0, 1), token);
            if (n == 0) break;
            header.Add(one[0]);

            int c = header.Count;
            if (c >= 4 && header[c - 4] == (byte)'\r' && header[c - 3] == (byte)'\n'
                && header[c - 2] == (byte)'\r' && header[c - 1] == (byte)'\n')
            {
                headerEnd = c;
                break;
            }
        }

        if (headerEnd < 0) return (null, "/", Array.Empty<byte>());

        var lines = Encoding.ASCII.GetString(header.ToArray(), 0, headerEnd).Split("\r\n");
        var first = lines.Length > 0 ? lines[0].Split(' ') : Array.Empty<string>();
        string method = first.Length > 0 ? first[0] : "GET";
        string path = first.Length > 1 ? first[1] : "/";
        int query = path.IndexOf('?');
        if (query >= 0) path = path[..query];

        int contentLength = 0;
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            if (!lines[i][..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
            int.TryParse(lines[i][(colon + 1)..].Trim(), out contentLength);
        }

        byte[] body = Array.Empty<byte>();
        if (contentLength > 0 && contentLength <= 32 * 1024 * 1024)
        {
            body = new byte[contentLength];
            int read = 0;
            while (read < contentLength)
            {
                int n = await stream.ReadAsync(body.AsMemory(read, contentLength - read), token);
                if (n == 0) break;
                read += n;
            }

            if (read < contentLength) Array.Resize(ref body, read);
        }

        return (method, path, body);
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream, int status, string contentType, byte[] body, CancellationToken token)
    {
        string reason = status == 200 ? "OK" : status == 400 ? "Bad Request" : "Not Found";
        string head = $"HTTP/1.1 {status} {reason}\r\n"
                      + $"Content-Type: {contentType}\r\n"
                      + $"Content-Length: {body.Length}\r\n"
                      + "Cache-Control: no-store\r\n"
                      + "Connection: close\r\n\r\n";
        var headBytes = Encoding.ASCII.GetBytes(head);
        await stream.WriteAsync(headBytes, token);
        await stream.WriteAsync(body, token);
        await stream.FlushAsync(token);
    }

    /// <summary>取本机局域网 IPv4（优先无线/有线网卡，跳过虚拟网卡与回环）。</summary>
    private static string FindLanAddress()
    {
        string? fallback = null;

        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                string ip = ua.Address.ToString();
                if (ip.StartsWith("169.254.", StringComparison.Ordinal) || ip.StartsWith("127.", StringComparison.Ordinal))
                    continue;

                bool preferred = ni.NetworkInterfaceType is NetworkInterfaceType.Wireless80211
                    or NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet;
                if (preferred) return ip;
                fallback ??= ip;
            }
        }

        return fallback ?? "127.0.0.1";
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _listener?.Stop();
        }
        catch
        {
            // 忽略
        }

        _listener = null;
        _cts.Dispose();
    }

    /// <summary>手机端页面：大按钮翻页 + 上传/拍照，自动适配深/浅色。</summary>
    private const string PageHtml = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1, maximum-scale=1, user-scalable=no">
<title>SETBoard 班级联动</title>
<style>
  :root { color-scheme: light dark; --bg:#f2f6f9; --card:#ffffff; --fg:#16242e; --sub:#5c7284; --line:#d5e0e8; --accent:#1a6fb0; --accent2:#e8f1f8; }
  @media (prefers-color-scheme: dark) {
    :root { --bg:#0c1b24; --card:#16262f; --fg:#eaf3fa; --sub:#9fb4c1; --line:#2b3a45; --accent:#4dabf7; --accent2:#1d3140; }
  }
  * { box-sizing: border-box; -webkit-tap-highlight-color: transparent; }
  body { margin:0; min-height:100vh; background:var(--bg); color:var(--fg);
         font-family:-apple-system,BlinkMacSystemFont,"PingFang SC","Microsoft YaHei",sans-serif;
         display:flex; flex-direction:column; align-items:center; padding:24px 18px; }
  h1 { font-size:19px; margin:0 0 6px; font-weight:600; }
  .status { color:var(--sub); font-size:14px; margin-bottom:22px; }
  .status b { color:var(--accent); font-weight:600; }
  .pager { display:grid; grid-template-columns:1fr 1fr; gap:14px; width:100%; max-width:460px; }
  button { border:none; border-radius:18px; padding:26px 0; font-size:22px; font-weight:600;
           color:var(--fg); background:var(--card); border:1px solid var(--line);
           box-shadow:0 6px 18px rgba(0,0,0,.06); transition:transform .08s ease, opacity .15s; }
  button:active { transform:scale(.97); }
  button:disabled { opacity:.35; }
  button.primary { background:var(--accent); color:#fff; border-color:transparent; }
  .photo { width:100%; max-width:460px; margin-top:26px; }
  .upload { display:flex; align-items:center; justify-content:center; gap:10px; width:100%;
            padding:18px; border-radius:18px; border:2px dashed var(--line);
            color:var(--sub); font-size:16px; background:var(--card); }
  .upload.busy { opacity:.6; }
  .upload input { display:none; }
  .hint { color:var(--sub); font-size:12px; margin-top:12px; text-align:center; line-height:1.6; }
  #toast { position:fixed; left:50%; bottom:34px; transform:translateX(-50%) translateY(20px);
           background:#000c; color:#fff; padding:10px 20px; border-radius:22px; font-size:14px;
           opacity:0; pointer-events:none; transition:.2s; white-space:nowrap; }
  #toast.show { opacity:1; transform:translateX(-50%) translateY(0); }
</style>
</head>
<body>
  <h1>SETBoard 班级联动</h1>
  <div class="status">当前模式：<b id="mode">白板</b> · 第 <b id="page">1</b> / <span id="pages">1</span> 页</div>

  <div class="pager">
    <button id="prev">上一页</button>
    <button id="next" class="primary">下一页</button>
  </div>

  <div class="photo" id="photoSection">
    <label class="upload" id="uploadBox">
      <span id="uploadText">拍照 / 上传照片到白板</span>
      <input id="file" type="file" accept="image/*" capture="environment">
    </label>
    <div class="hint">照片会上传到电脑并插入当前白板页<br>请确保手机与电脑连接同一网络</div>
  </div>

  <div id="toast"></div>

<script>
  const modeEl = document.getElementById('mode');
  const pageEl = document.getElementById('page');
  const pagesEl = document.getElementById('pages');
  const prevBtn = document.getElementById('prev');
  const nextBtn = document.getElementById('next');
  const fileEl = document.getElementById('file');
  const uploadBox = document.getElementById('uploadBox');
  const uploadText = document.getElementById('uploadText');
  const toastEl = document.getElementById('toast');
  let state = { mode: 'board', page: 1, pages: 1 };
  let toastTimer = null;

  function toast(msg) {
    toastEl.textContent = msg;
    toastEl.classList.add('show');
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => toastEl.classList.remove('show'), 1800);
  }

  function render() {
    const ppt = state.mode === 'ppt';
    modeEl.textContent = ppt ? 'PPT' : '白板';
    pageEl.textContent = state.page;
    pagesEl.textContent = state.pages;
    prevBtn.disabled = state.page <= 1;
    nextBtn.disabled = state.page >= state.pages;
    document.getElementById('photoSection').style.display = ppt ? 'none' : '';
  }

  async function request(path) {
    const res = await fetch(path, { cache: 'no-store' });
    return await res.json();
  }

  async function refresh() {
    try { state = await request('/api/state'); render(); } catch (e) { /* 网络抖动忽略 */ }
  }

  async function turn(delta) {
    try {
      state = await request(delta > 0 ? '/api/next' : '/api/prev');
      render();
    } catch (e) {
      toast('操作失败，请确认电脑端仍在运行');
    }
  }

  prevBtn.onclick = () => turn(-1);
  nextBtn.onclick = () => turn(1);

  fileEl.onchange = async () => {
    const file = fileEl.files && fileEl.files[0];
    if (!file) return;
    uploadBox.classList.add('busy');
    uploadText.textContent = '正在上传…';
    try {
      const res = await fetch('/api/photo', {
        method: 'POST',
        headers: { 'Content-Type': file.type || 'application/octet-stream' },
        body: file
      });
      if (!res.ok) throw new Error('upload failed');
      toast('已发送到白板');
    } catch (e) {
      toast('上传失败，请检查网络');
    } finally {
      uploadBox.classList.remove('busy');
      uploadText.textContent = '拍照 / 上传照片到白板';
      fileEl.value = '';
    }
  };

  refresh();
  setInterval(refresh, 1500);
</script>
</body>
</html>
""";
}
