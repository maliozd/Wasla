using System.Diagnostics;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Wasla.UnitTests.Admin;

/// <summary>
/// A minimal Chrome DevTools Protocol driver for layout checks that need a real rendering engine. It launches an
/// installed Chromium browser (Edge or Chrome, or the one named by <c>WASLA_TEST_BROWSER</c>) headless with a
/// throw-away profile, and is disposed with its whole process tree (see <see cref="HeadlessBrowserCleanup"/>). A caller
/// owns the browser once it is in an <c>await using</c>; setup before that point goes through <see cref="SetUpAsync"/>.
/// No package dependency.
/// </summary>
internal sealed class HeadlessChromium : IAsyncDisposable
{
    public const string BrowserVariable = "WASLA_TEST_BROWSER";

    private readonly IBrowserProcessTree _processes;
    private readonly BrowserProfile _profile;
    private readonly HeadlessBrowserCleanup _cleanup;
    private readonly ClientWebSocket _socket;
    private int _nextId;

    // The requests of the page that failed since its navigation began, as the browser's log names them.
    private readonly List<(string Url, string Text)> _failedRequests = [];

    // Media features the machine would otherwise decide. A GitHub runner reports reduced motion and a developer machine
    // usually does not, which changes the page (AdminLTE shows every .fade element under reduced motion), so every
    // browser starts with the same values.
    private readonly Dictionary<string, string> _mediaFeatures = new() { ["prefers-reduced-motion"] = "no-preference" };

    /// <summary>Takes ownership of the processes and the profile; tests construct it around a stand-in process.</summary>
    internal HeadlessChromium(IBrowserProcessTree processes, BrowserProfile profile, ClientWebSocket socket)
    {
        _processes = processes;
        _profile = profile;
        _socket = socket;
        _cleanup = new HeadlessBrowserCleanup(processes, profile);
    }

    /// <summary>The profile directory this browser was started with.</summary>
    internal string ProfilePath => _profile.Path;

    /// <summary>The processes this browser has started so far, the browser process first. Valid until disposal.</summary>
    internal IReadOnlyList<IBrowserProcess> TrackedProcesses() => _processes.Refresh();

    public static string? FindExecutable()
    {
        var configured = Environment.GetEnvironmentVariable(BrowserVariable);
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return configured;

        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        };
        var relative = new[]
        {
            Path.Combine("Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine("Google", "Chrome", "Application", "chrome.exe")
        };
        return roots
            .Where(root => !string.IsNullOrEmpty(root))
            .SelectMany(root => relative.Select(path => Path.Combine(root, path)))
            .FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// The Windows application-compatibility layer. Edge started with it relaunches itself without it (adding
    /// <c>--edge-skip-compat-layer-relaunch</c>) and the started process exits with code 0, so the browser is never
    /// the process the driver started. Some shells set it for every process they run.
    /// </summary>
    internal const string CompatibilityLayerVariable = "__COMPAT_LAYER";

    /// <summary>How long the browser may take to write a usable DevTools port file and expose a page target.</summary>
    internal static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(30);

    public static Task<HeadlessChromium> StartAsync(string executable, CancellationToken ct) =>
        StartAsync(executable, StartupTimeout, Process.Start, ct);

    /// <summary>Starts the browser with extra command-line switches, for example <c>--host-resolver-rules</c>.</summary>
    public static Task<HeadlessChromium> StartAsync(string executable, IReadOnlyList<string> arguments, CancellationToken ct) =>
        StartAsync(executable, StartupTimeout, Process.Start, ct, arguments);

    /// <summary>
    /// Starts the browser through <paramref name="launch"/> (tests substitute another process). When startup fails or
    /// is cancelled, the process tree is killed and the profile deleted before the exception propagates. A failure
    /// other than the caller's cancellation first writes <see cref="BrowserStartupDiagnostics"/> to the test output
    /// (to <paramref name="report"/> in the driver's tests), with the port file state the wait last saw: the report reads
    /// nothing again. Tests also substitute the port file read (<paramref name="readPortFile"/>).
    /// </summary>
    internal static async Task<HeadlessChromium> StartAsync(
        string executable, TimeSpan timeout, Func<ProcessStartInfo, Process?> launch, CancellationToken ct,
        IReadOnlyList<string>? arguments = null,
        Func<string, CancellationToken, Task<string>>? readPortFile = null,
        Action<string>? report = null)
    {
        var profile = BrowserProfile.Create();
        BrowserProcessTree? processes = null;
        BrowserStartupDiagnostics? diagnostics = null;
        var startup = new Stopwatch();
        var portState = BrowserStartupDiagnostics.NotReadYet;
        var portStateAt = TimeSpan.Zero;
        ClientWebSocket? socket = null;
        HeadlessChromium started;
        try
        {
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            foreach (var argument in new[]
                     {
                         "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
                         "--disable-extensions", "--disable-background-networking", "--remote-debugging-port=0",
                         $"--user-data-dir={profile.Path}"
                     }.Concat(arguments ?? []).Append("about:blank"))
                start.ArgumentList.Add(argument);
            // The relaunched copy would be outside the started process tree: startup would fail when the started
            // process exits, and the copy would outlive cleanup. Without the layer, the started process is the browser.
            start.Environment.Remove(CompatibilityLayerVariable);

            var browser = launch(start) ?? throw new InvalidOperationException("The browser did not start.");
            processes = BrowserProcessTree.Track(browser, Path.GetFileName(executable));
            diagnostics = BrowserStartupDiagnostics.Attach(browser, Path.GetFileName(executable));
            browser.BeginErrorReadLine();
            browser.BeginOutputReadLine();

            // Edge may still hold the file open while writing it, so a non-empty file is not yet a readable one.
            startup.Start();
            var portFile = Path.Combine(profile.Path, DevToolsActivePort.FileName);
            var readPort = readPortFile ?? DevToolsActivePort.ReadAsync;
            var endpoint = await DevToolsActivePort.WaitAsync(
                token => readPort(portFile, token),
                () => DescribeExit(browser), () => startup.Elapsed, Task.Delay, timeout, ct,
                state => (portState, portStateAt) = (state, startup.Elapsed));

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{endpoint.Port}") };
            string? pageSocket = null;
            while (pageSocket is null)
            {
                var targets = await http.GetFromJsonAsync<JsonElement>("/json/list", ct);
                pageSocket = targets.EnumerateArray()
                    .Where(t => t.GetProperty("type").GetString() == "page")
                    .Select(t => t.GetProperty("webSocketDebuggerUrl").GetString())
                    .FirstOrDefault();
                if (pageSocket is null)
                {
                    if (startup.Elapsed > timeout)
                        throw new TimeoutException("The browser exposed no page target.");
                    await Task.Delay(100, ct);
                }
            }

            socket = new ClientWebSocket();
            await socket.ConnectAsync(new Uri(pageSocket), ct);
            // Track the processes the browser started with while their parents still run; cleanup looks again.
            processes.Refresh();
            started = new HeadlessChromium(processes, profile, socket);
            StartObserver.Value?.Invoke(started);
        }
        catch (Exception startupFailure)
        {
            socket?.Dispose();
            // Before the cleanup kills the browser and deletes its profile, which hold what explains the failure.
            if (diagnostics is not null && !(startupFailure is OperationCanceledException && ct.IsCancellationRequested))
                await diagnostics.ReportAsync(startupFailure, startup.Elapsed, portState, portStateAt, report);
            await CleanUpAfterAsync(startupFailure, new HeadlessBrowserCleanup(processes, profile).RunAsync);
            throw;
        }

        return await started.SetUpAsync(async browser =>
        {
            await browser.EmulateMediaAsync(ct);
            await browser.EmulateFocusAsync(ct);
            await browser.SendAsync("Log.enable", new { }, ct);
        });
    }

    private static readonly AsyncLocal<Action<HeadlessChromium>?> StartObserver = new();

    /// <summary>
    /// Calls <paramref name="observer"/> with every browser started from the calling flow (and the flows it awaits) until
    /// the returned scope is disposed, as soon as the browser runs and before its starter returns it. A test uses it to
    /// reach a browser that a helper never handed over, for example one a failed setup left behind.
    /// </summary>
    internal static IDisposable ObserveStarts(Action<HeadlessChromium> observer)
    {
        var previous = StartObserver.Value;
        StartObserver.Value = observer;
        return new StartObservation(previous);
    }

    private sealed class StartObservation(Action<HeadlessChromium>? previous) : IDisposable
    {
        public void Dispose() => StartObserver.Value = previous;
    }

    private static string? DescribeExit(Process process)
    {
        if (!process.HasExited)
            return null;
        try { return $"exited with code {process.ExitCode}"; }
        catch (InvalidOperationException) { return "exited"; }
    }

    public Task SetCookieAsync(Uri origin, string name, string value, CancellationToken ct) =>
        SendAsync("Network.setCookie", new { name, value, url = origin.GetLeftPart(UriPartial.Authority) + "/" }, ct);

    /// <summary>
    /// Slows the page's main thread by <paramref name="rate"/> (1 = no slowdown), as a loaded machine would, so a page is
    /// painted while it is still being parsed. Applies to this browser's page until it is closed.
    /// </summary>
    public Task SetCpuThrottlingAsync(double rate, CancellationToken ct) =>
        SendAsync("Emulation.setCPUThrottlingRate", new { rate }, ct);

    /// <summary>
    /// Takes the page's network away or gives it back (DevTools network emulation), as a dropped connection does: while
    /// offline every request fails at once, and the page receives the offline and online events.
    /// </summary>
    public async Task SetOfflineAsync(bool offline, CancellationToken ct)
    {
        await SendAsync("Network.enable", new { }, ct);
        await SendAsync("Network.emulateNetworkConditions", new { offline, latency = 0, downloadThroughput = -1, uploadThroughput = -1 }, ct);
    }

    /// <summary>Stops the page that is loading, as the browser's stop button does.</summary>
    public Task StopLoadingAsync(CancellationToken ct) => SendAsync("Page.stopLoading", new { }, ct);

    public Task SetViewportAsync(int width, int height, bool mobile, CancellationToken ct) =>
        SendAsync("Emulation.setDeviceMetricsOverride", new { width, height, deviceScaleFactor = 1, mobile }, ct);

    /// <summary>Emulates the operating-system color scheme ("light" or "dark"); open pages receive the change event.</summary>
    public Task SetSystemColorSchemeAsync(string scheme, CancellationToken ct)
    {
        _mediaFeatures["prefers-color-scheme"] = scheme;
        return EmulateMediaAsync(ct);
    }

    /// <summary>
    /// Emulates the operating-system motion preference ("reduce" or "no-preference") for this browser only; every browser
    /// starts with "no-preference".
    /// </summary>
    public Task SetReducedMotionAsync(string preference, CancellationToken ct)
    {
        _mediaFeatures["prefers-reduced-motion"] = preference;
        return EmulateMediaAsync(ct);
    }

    /// <summary>
    /// Emulates forced colours ("active" or "none"), as a Windows contrast theme turns them on; the system palette is the
    /// light or dark one of the emulated color scheme. Every browser starts without it.
    /// </summary>
    public Task SetForcedColorsAsync(string value, CancellationToken ct)
    {
        _mediaFeatures["forced-colors"] = value;
        return EmulateMediaAsync(ct);
    }

    // Each call replaces the whole emulated list, so every feature set so far is sent again.
    private Task EmulateMediaAsync(CancellationToken ct) =>
        SendAsync("Emulation.setEmulatedMedia", new { features = _mediaFeatures.Select(f => new { name = f.Key, value = f.Value }).ToArray() }, ct);

    // A headless Chrome page does not have focus (document.hasFocus() is false), so Chrome holds back the focus
    // event of a script's element.focus(). A page that passes focus on from that event, as the hidden signup district
    // list does to its search field, then never does. Focus emulation gives the page focus, as a user's window has.
    private Task EmulateFocusAsync(CancellationToken ct) =>
        SendAsync("Emulation.setFocusEmulationEnabled", new { enabled = true }, ct);

    /// <summary>Runs a script in every new document before any of the page's own scripts.</summary>
    public async Task AddScriptBeforePageScriptsAsync(string source, CancellationToken ct)
    {
        await SendAsync("Page.enable", new { }, ct);
        await SendAsync("Page.addScriptToEvaluateOnNewDocument", new { source }, ct);
    }

    /// <summary>
    /// Presses and releases one key as real keyboard input (Escape, Tab, Enter, a space, the arrows, Home, End, Backspace
    /// or Delete), with optional Shift.
    /// </summary>
    public async Task PressKeyAsync(string key, bool shift, CancellationToken ct)
    {
        var (code, keyCode, text) = key switch
        {
            "Escape" => ("Escape", 27, (string?)null),
            "Tab" => ("Tab", 9, null),
            "ArrowLeft" => ("ArrowLeft", 37, null),
            "ArrowRight" => ("ArrowRight", 39, null),
            "ArrowUp" => ("ArrowUp", 38, null),
            "ArrowDown" => ("ArrowDown", 40, null),
            "Home" => ("Home", 36, null),
            "End" => ("End", 35, null),
            "Backspace" => ("Backspace", 8, null),
            "Delete" => ("Delete", 46, null),
            "Enter" => ("Enter", 13, "\r"),
            " " => ("Space", 32, " "),
            _ => throw new ArgumentOutOfRangeException(nameof(key), key, "Unsupported key.")
        };
        var modifiers = shift ? 8 : 0;
        // CDP rejects a null text field, so keys without text (Escape, Tab, arrows, Home, End) send a rawKeyDown without it.
        object down = text is null
            ? new { type = "rawKeyDown", key, code, windowsVirtualKeyCode = keyCode, nativeVirtualKeyCode = keyCode, modifiers }
            : new { type = "keyDown", key, code, windowsVirtualKeyCode = keyCode, nativeVirtualKeyCode = keyCode, modifiers, text };
        await SendAsync("Input.dispatchKeyEvent", down, ct);
        await SendAsync("Input.dispatchKeyEvent", new { type = "keyUp", key, code, windowsVirtualKeyCode = keyCode, nativeVirtualKeyCode = keyCode, modifiers }, ct);
    }

    /// <summary>Enter held down: one key press, then its automatic repeats, then the release.</summary>
    public async Task HoldEnterAsync(int repeats, TimeSpan interval, CancellationToken ct)
    {
        for (var i = 0; i <= repeats; i++)
        {
            await SendAsync("Input.dispatchKeyEvent", new { type = "keyDown", key = "Enter", code = "Enter", windowsVirtualKeyCode = 13, nativeVirtualKeyCode = 13, text = "\r", autoRepeat = i > 0 }, ct);
            await Task.Delay(interval, ct);
        }

        await SendAsync("Input.dispatchKeyEvent", new { type = "keyUp", key = "Enter", code = "Enter", windowsVirtualKeyCode = 13, nativeVirtualKeyCode = 13 }, ct);
    }

    /// <summary>Ctrl+A as real keyboard input: selects the text of the focused field.</summary>
    public async Task PressSelectAllAsync(CancellationToken ct)
    {
        const int Ctrl = 2;
        await SendAsync("Input.dispatchKeyEvent", new { type = "rawKeyDown", key = "a", code = "KeyA", windowsVirtualKeyCode = 65, nativeVirtualKeyCode = 65, modifiers = Ctrl, commands = new[] { "selectAll" } }, ct);
        await SendAsync("Input.dispatchKeyEvent", new { type = "keyUp", key = "a", code = "KeyA", windowsVirtualKeyCode = 65, nativeVirtualKeyCode = 65, modifiers = Ctrl }, ct);
    }

    /// <summary>
    /// Types text into the focused field as the keyboard would (trusted input events), replacing any selected text. A
    /// paste goes through the same path in Chromium, so this also stands for pasting into a field.
    /// </summary>
    public Task InsertTextAsync(string text, CancellationToken ct) => SendAsync("Input.insertText", new { text }, ct);

    /// <summary>
    /// A real left mouse click at a viewport point: whatever element is on top there receives it. A clickCount of 2 is the
    /// second click of a double click.
    /// </summary>
    public async Task ClickAtAsync(double x, double y, CancellationToken ct, int clickCount = 1)
    {
        await PressMouseAsync(x, y, ct, clickCount);
        await ReleaseMouseAsync(x, y, ct, clickCount);
    }

    /// <summary>Moves the mouse to a viewport point and presses the left button there, without letting it go.</summary>
    public async Task PressMouseAsync(double x, double y, CancellationToken ct, int clickCount = 1)
    {
        await SendAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y }, ct);
        await SendAsync("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button = "left", buttons = 1, clickCount }, ct);
    }

    /// <summary>Lets the left button go at a viewport point: the end of <see cref="PressMouseAsync"/>.</summary>
    public Task ReleaseMouseAsync(double x, double y, CancellationToken ct, int clickCount = 1) =>
        SendAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button = "left", buttons = 0, clickCount }, ct);

    /// <summary>A real tap of a finger at a viewport point: touch events, from which the browser makes the click.</summary>
    public async Task TapAtAsync(double x, double y, CancellationToken ct)
    {
        await SendAsync("Input.dispatchTouchEvent", new { type = "touchStart", touchPoints = new[] { new { x, y } } }, ct);
        await SendAsync("Input.dispatchTouchEvent", new { type = "touchEnd", touchPoints = Array.Empty<object>() }, ct);
    }

    /// <summary>Moves the mouse to a viewport point without pressing a button: whatever element is on top there is hovered.</summary>
    public Task MoveMouseAsync(double x, double y, CancellationToken ct) =>
        SendAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y }, ct);

    /// <summary>A PNG of the viewport as the browser draws it now (for pull request screenshots; nothing asserts on it).</summary>
    public async Task<byte[]> CaptureScreenshotAsync(CancellationToken ct)
    {
        var reply = await SendAsync("Page.captureScreenshot", new { format = "png" }, ct);
        return Convert.FromBase64String(reply.GetProperty("result").GetProperty("data").GetString() ?? string.Empty);
    }

    /// <summary>A real mouse-wheel scroll at a viewport point.</summary>
    public Task WheelAsync(double x, double y, double deltaY, CancellationToken ct) =>
        SendAsync("Input.dispatchMouseEvent", new { type = "mouseWheel", x, y, deltaX = 0, deltaY }, ct);

    /// <summary>How long a navigation may take until the new document has finished loading.</summary>
    internal static readonly TimeSpan NavigationTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Navigates and waits until the new document has finished loading.</summary>
    public Task NavigateAsync(Uri url, CancellationToken ct) => NavigateAsync(url, NavigationTimeout, ct);

    /// <summary>
    /// Navigates and waits until the new document has finished loading. On timeout, the exception says where the page
    /// is and what it still waits for, so a failure on another machine (CI) can be diagnosed from the message alone.
    /// A document also finishes loading when the network lost one of its own stylesheets or scripts, and then looks or
    /// behaves like no page of the product. Such a page is loaded once more, and the test output says what was lost; when
    /// it happens again, the navigation fails with that. A file the server answered with an error is only named: that is
    /// the page as the product serves it.
    /// </summary>
    internal async Task NavigateAsync(Uri url, TimeSpan timeout, CancellationToken ct)
    {
        await LoadAsync(url, timeout, ct);
        var missing = await MissingFilesAsync(ct);
        if (missing.Length == 0)
            return;

        var report = $"{url} loaded without a file of its own: {string.Join("; ", missing.Select(file => file.Text))}";
        var again = missing.Any(file => file.Lost);
        TestContext.Current.TestOutputHelper?.WriteLine(report + (again ? ". Loading it once more." : "."));
        if (!again)
            return;

        await EvaluateAsync<bool>("window.__waslaFileLost = true", ct);
        await LoadAsync(url, timeout, ct);
        missing = await MissingFilesAsync(ct);
        if (missing.Any(file => file.Lost))
            throw new InvalidOperationException($"{report}; and again: {string.Join("; ", missing.Select(file => file.Text))}");
    }

    private async Task LoadAsync(Uri url, TimeSpan timeout, CancellationToken ct)
    {
        _failedRequests.Clear();
        await SendAsync("Page.navigate", new { url = url.ToString() }, ct);
        var deadline = DateTime.UtcNow + timeout;
        while (await EvaluateAsync<bool>(
                   $"location.href === {JsonSerializer.Serialize(url.ToString())} && !window.__waslaFileLost && document.readyState === 'complete'", ct) is false)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"{url} did not finish loading: {await DescribeLoadAsync(ct)}");
            await Task.Delay(100, ct);
        }
    }

    /// <summary>
    /// The document's own stylesheets and scripts that it does not have, with the browser's error. Lost: the server did not
    /// refuse them.
    /// </summary>
    private async Task<(string Text, bool Lost)[]> MissingFilesAsync(CancellationToken ct)
    {
        // A stylesheet that did not load has no sheet, whether an error was reported or not; a script shows nothing itself.
        var files = await EvaluateAsync<JsonElement>("""
            [...document.querySelectorAll('link[rel~="stylesheet"][href], script[src]')]
              .map(e => ({ url: e.href || e.src, unloaded: e.tagName === 'LINK' && !e.disabled && !e.sheet }))
              .filter(f => f.url.startsWith(location.origin + '/'))
            """, ct);
        var missing = new List<(string Text, bool Lost)>();
        foreach (var file in files.EnumerateArray())
        {
            var url = file.GetProperty("url").GetString()!;
            var error = _failedRequests.Where(request => request.Url == url).Select(request => request.Text).FirstOrDefault();
            if (error is not null || file.GetProperty("unloaded").GetBoolean())
                missing.Add(($"{new Uri(url).AbsolutePath} ({error ?? "no error reported"})", error is null || error.Contains("net::ERR_", StringComparison.Ordinal)));
        }

        return [.. missing.Distinct()];
    }

    // What holds the load event back: the parser-blocking script (while the document is still loading), and images,
    // stylesheets, frames and media that have not finished. Same-origin URLs are shown as paths; a browser error page
    // (chrome-error://chromewebdata/, shown for example for an HTTP error without a body) keeps its scheme.
    private const string LoadState = """
        (() => {
          const short = u => {
            try {
              const x = new URL(u, location.href);
              if (!x.protocol.startsWith('http')) return (x.protocol + '//' + x.host + x.pathname).slice(0, 80);
              return (x.origin === location.origin ? '' : x.host) + x.pathname;
            } catch (e) { return String(u).slice(0, 80); }
          };
          const scripts = [...document.scripts], last = scripts[scripts.length - 1];
          const pending = [
            ...(document.readyState === 'loading' && last ? ['parser at ' + (last.src ? 'script ' + short(last.src) : 'inline script ' + scripts.length)] : []),
            ...[...document.images].filter(i => i.src && !i.complete).map(i => 'img ' + short(i.currentSrc || i.src)),
            ...[...document.querySelectorAll('link[rel~="stylesheet"][href]')].filter(l => !l.sheet).map(l => 'stylesheet ' + short(l.href)),
            ...[...document.querySelectorAll('iframe')].map(f => 'iframe ' + short(f.src || 'about:blank')),
            ...[...document.querySelectorAll('audio, video')].filter(m => m.readyState < 2 && m.networkState === 2).map(m => m.tagName.toLowerCase() + ' ' + short(m.currentSrc))
          ];
          return 'at ' + short(location.href) + location.search + ', readyState ' + document.readyState + ', fonts ' + document.fonts.status + ', '
            + (pending.length ? 'pending: ' + pending.slice(0, 10).join(', ') : 'no pending script, image, stylesheet, frame or media');
        })()
        """;

    private async Task<string> DescribeLoadAsync(CancellationToken ct)
    {
        try { return await EvaluateAsync<string>(LoadState, ct); }
        catch (InvalidOperationException ex) { return "page state unavailable (" + ex.Message + ")"; }
    }

    /// <summary>
    /// Waits until a navigation the page started itself (a form post, a link) has replaced the document that set
    /// <c>window[oldDocumentMarker]</c>, and the new document has finished loading: the same budget and the same timeout
    /// message as <see cref="NavigateAsync(Uri, CancellationToken)"/>. The marker tells the new document from the one being
    /// left, which can still change (live updates) until it is replaced. On timeout the message says whether the page
    /// never left or what the new document still waits for.
    /// </summary>
    public async Task WaitForNavigationAsync(string oldDocumentMarker, CancellationToken ct)
    {
        var marker = JsonSerializer.Serialize(oldDocumentMarker);
        var deadline = DateTime.UtcNow + NavigationTimeout;
        while (true)
        {
            try
            {
                if (await EvaluateAsync<bool>($"!window[{marker}] && document.readyState === 'complete'", ct))
                    return;
            }
            catch (InvalidOperationException)
            {
                // The document is being replaced.
            }

            if (DateTime.UtcNow > deadline)
            {
                bool left;
                try { left = !await EvaluateAsync<bool>($"!!window[{marker}]", ct); }
                catch (InvalidOperationException) { left = true; }
                throw new TimeoutException(left
                    ? $"The new document did not finish loading: {await DescribeLoadAsync(ct)}"
                    : $"The page never left ({await DescribeLoadAsync(ct)}).");
            }

            await Task.Delay(100, ct);
        }
    }

    /// <summary>Polls a boolean expression until it is true or the time runs out.</summary>
    public async Task<bool> WaitForAsync(string expression, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await EvaluateAsync<bool>(expression, ct))
                return true;
            await Task.Delay(100, ct);
        }

        return false;
    }

    public async Task<T> EvaluateAsync<T>(string expression, CancellationToken ct)
    {
        var response = await SendAsync("Runtime.evaluate", new { expression, returnByValue = true, awaitPromise = true }, ct);
        var result = response.GetProperty("result");
        if (result.TryGetProperty("exceptionDetails", out var error))
            throw new InvalidOperationException("Script failed: " + error);
        return result.GetProperty("result").GetProperty("value").Deserialize<T>()!;
    }

    /// <summary>
    /// The role and accessible name the browser computes for every element matching <paramref name="selector"/>, in
    /// document order, read from its accessibility tree (the CDP Accessibility domain) rather than recomputed in script.
    /// An element the tree ignores (for example one with <c>display: none</c>) has <see cref="AccessibleNode.Ignored"/>.
    /// </summary>
    public async Task<IReadOnlyList<AccessibleNode>> AccessibleNodesAsync(string selector, CancellationToken ct)
    {
        var document = await SendAsync("DOM.getDocument", new { depth = 0 }, ct);
        var root = document.GetProperty("result").GetProperty("root").GetProperty("nodeId").GetInt32();
        var matches = await SendAsync("DOM.querySelectorAll", new { nodeId = root, selector }, ct);
        var nodes = new List<AccessibleNode>();
        foreach (var nodeId in matches.GetProperty("result").GetProperty("nodeIds").EnumerateArray())
        {
            var tree = await SendAsync("Accessibility.getPartialAXTree", new { nodeId = nodeId.GetInt32(), fetchRelatives = false }, ct);
            var node = tree.GetProperty("result").GetProperty("nodes")[0];
            nodes.Add(new AccessibleNode(
                AxValue(node, "role"),
                AxValue(node, "name") ?? "",
                node.TryGetProperty("ignored", out var ignored) && ignored.GetBoolean()));
        }

        return nodes;
    }

    private static string? AxValue(JsonElement node, string property) =>
        node.TryGetProperty(property, out var value) && value.TryGetProperty("value", out var text) ? text.GetString() : null;

    private async Task<JsonElement> SendAsync(string method, object parameters, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters });
        await _socket.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, ct);

        var buffer = new byte[64 * 1024];
        while (true)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult received;
            do
            {
                received = await _socket.ReceiveAsync(buffer, ct);
                message.Write(buffer, 0, received.Count);
            }
            while (!received.EndOfMessage);

            using var document = JsonDocument.Parse(Encoding.UTF8.GetString(message.ToArray()));
            // Failed requests are kept; other events (no id) and other responses are skipped. Only this command's reply is
            // returned.
            if (document.RootElement.TryGetProperty("method", out var name) && name.GetString() == "Log.entryAdded")
                KeepFailedRequest(document.RootElement.GetProperty("params").GetProperty("entry"));
            if (document.RootElement.TryGetProperty("id", out var replyId) && replyId.GetInt32() == id)
            {
                if (document.RootElement.TryGetProperty("error", out var error))
                    throw new InvalidOperationException($"{method} failed: {error}");
                return document.RootElement.Clone();
            }
        }
    }

    /// <summary>The page's requests that failed since its navigation began, for a failure message.</summary>
    internal string DescribeFailedRequests() =>
        _failedRequests.Count == 0 ? "no request failed" : string.Join("; ", _failedRequests.Select(request => $"{request.Url} ({request.Text})"));

    private void KeepFailedRequest(JsonElement entry)
    {
        if (entry.GetProperty("source").GetString() == "network" && entry.TryGetProperty("url", out var url))
            _failedRequests.Add((url.GetString() ?? "", entry.GetProperty("text").GetString() ?? ""));
    }

    /// <summary>
    /// Runs setup on a browser its caller does not own yet: cookies, viewport, a first page. If setup throws (a failed
    /// command, a skip, cancellation), the browser is disposed before the exception propagates, because the caller's
    /// <c>await using</c> takes over only once this returns.
    /// </summary>
    public async Task<HeadlessChromium> SetUpAsync(Func<HeadlessChromium, Task> setUp)
    {
        try
        {
            await setUp(this);
            return this;
        }
        catch (Exception setUpFailure)
        {
            await CleanUpAfterAsync(setUpFailure, async () => await DisposeAsync());
            throw;
        }
    }

    /// <summary>
    /// Kills the browser's process tree and deletes its profile; repeated and concurrent calls share one cleanup. Throws
    /// <see cref="HeadlessBrowserCleanupException"/> when a process or the profile outlives the bounded cleanup.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        try { _socket.Dispose(); } catch (WebSocketException) { }
        await _cleanup.RunAsync();
    }

    /// <summary>Cleans up after <paramref name="failure"/>; when the cleanup fails too, both are reported together.</summary>
    private static async Task CleanUpAfterAsync(Exception failure, Func<Task> cleanUp)
    {
        try
        {
            await cleanUp();
        }
        catch (HeadlessBrowserCleanupException cleanupFailure)
        {
            throw new AggregateException("The browser failed and its cleanup failed too.", failure, cleanupFailure);
        }
    }
}

/// <summary>One element as the browser's accessibility tree exposes it: its computed role and accessible name.</summary>
internal sealed record AccessibleNode(string? Role, string Name, bool Ignored);
