using System.Text.Json;
using System.Diagnostics;
using System.Text;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using MimeKit.Text;

namespace Lit3Mail;

internal sealed class HtmlMailPreview : WebView2
{
    private const string PreviewHost = "lit3mail-preview.invalid";
    private const int MaxQuoteImageBytes = 32 * 1024 * 1024;
    private readonly SemaphoreSlim navigationGate = new(1);
    private static Task<CoreWebView2Environment>? sharedEnvironment;
    private readonly System.Windows.Forms.Timer memoryTimer = new() { Interval = 60_000 };
    private Form? memoryOwner;
    private bool lowMemoryRequested;
    private bool memoryTargetQueued;
    private bool? appliedMemoryTarget;
    private readonly Dictionary<Uri, (byte[] Bytes, string MediaType)> quoteImages = new();
    private readonly Dictionary<string, InlineMailImage> inlineResources = new(StringComparer.Ordinal);
    private int quoteImageBytes;
    private Task? initialization;
    private TaskCompletionSource<bool>? documentReady;
    private TaskCompletionSource<bool>? documentPrepared;
    private TaskCompletionSource<bool>? documentPainted;
    private Panel? loadingCover;
    private readonly string? customDataFolder;
    private ulong? navigationId;
    private string? navigationTarget;
    private byte[]? navigationDocument;
    private int displayVersion;
    private bool allowRemoteImages;
    private bool allowInlineImages;
    private bool darkScrollbars;
    internal event EventHandler? PreviewPointerPressed;
    internal event EventHandler? SaveEmailRequested;
    internal event Action<string>? OpenMailtoRequested;
    public HtmlMailPreview() : this(null) { }

    internal HtmlMailPreview(string? dataFolder)
    {
        customDataFolder = dataFolder;
        DefaultBackgroundColor = Color.White;
        KeyDown += (_, args) =>
        {
            if (args.KeyData == (Keys.Control | Keys.F))
            {
                args.SuppressKeyPress = true;
                _ = ShowFindAsync();
            }
        };
        memoryTimer.Tick += (_, _) =>
        {
            memoryTimer.Stop();
            if (Form.ActiveForm != memoryOwner)
                SetMemoryTarget(true);
        };
    }

    protected override void OnParentChanged(EventArgs e)
    {
        loadingCover?.Dispose();
        loadingCover = null;
        base.OnParentChanged(e);
        AttachMemoryOwner();
    }

    internal bool IsShowingDocument => Visible && loadingCover is not { Visible: true } && navigationGate.CurrentCount == 1;

    protected override void SetBoundsCore(int x, int y, int width, int height, BoundsSpecified specified)
    {
        base.SetBoundsCore(x, y, width, height, specified);
        if (loadingCover is { IsDisposed: false })
            loadingCover.Bounds = Bounds;
    }

    private void CoverInitialRender()
    {
        if (Parent is null)
            return;
        if (loadingCover is null || loadingCover.IsDisposed)
        {
            loadingCover = new Panel { BackColor = DefaultBackgroundColor, Bounds = Bounds, TabStop = false };
            Parent.Controls.Add(loadingCover);
        }
        loadingCover.Bounds = Bounds;
        loadingCover.Show();
        loadingCover.BringToFront();
        // A visible WebView can produce its first frame while its sibling cover
        // keeps the unpainted browser surface out of view.
        Show();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        UpdateMemoryPolicy();
    }

    private void AttachMemoryOwner()
    {
        var owner = FindForm();
        if (memoryOwner == owner)
            return;
        if (memoryOwner is not null)
        {
            memoryOwner.Activated -= MemoryOwnerActivated;
            memoryOwner.Deactivate -= MemoryOwnerDeactivated;
            memoryOwner.Resize -= MemoryOwnerChanged;
            memoryOwner.VisibleChanged -= MemoryOwnerChanged;
        }
        memoryOwner = owner;
        if (owner is not null)
        {
            owner.Activated += MemoryOwnerActivated;
            owner.Deactivate += MemoryOwnerDeactivated;
            owner.Resize += MemoryOwnerChanged;
            owner.VisibleChanged += MemoryOwnerChanged;
        }
        UpdateMemoryPolicy();
    }

    private void MemoryOwnerChanged(object? sender, EventArgs e) => UpdateMemoryPolicy();

    private void MemoryOwnerActivated(object? sender, EventArgs e)
    {
        memoryTimer.Stop();
        if (Visible && memoryOwner?.WindowState != FormWindowState.Minimized)
            SetMemoryTarget(false);
    }

    private void MemoryOwnerDeactivated(object? sender, EventArgs e)
    {
        // ActiveForm can still refer to the old window during Deactivate.
        if (Visible && memoryOwner is { Visible: true, WindowState: not FormWindowState.Minimized })
            memoryTimer.Start();
        else
            UpdateMemoryPolicy();
    }

    private void UpdateMemoryPolicy()
    {
        if (IsDisposed || Disposing)
            return;
        if (!Visible || memoryOwner is null || !memoryOwner.Visible || memoryOwner.WindowState == FormWindowState.Minimized)
        {
            memoryTimer.Stop();
            SetMemoryTarget(true);
        }
        else if (Form.ActiveForm == memoryOwner)
        {
            memoryTimer.Stop();
            SetMemoryTarget(false);
        }
        else if (!memoryTimer.Enabled)
            memoryTimer.Start();
    }

    private void SetMemoryTarget(bool low)
    {
        lowMemoryRequested = low;
        if (appliedMemoryTarget == low)
            return;
        if (memoryTargetQueued || !IsHandleCreated || IsDisposed || Disposing || CoreWebView2 is null)
            return;
        memoryTargetQueued = true;
        this.PostIfHandleAvailable(() =>
        {
            memoryTargetQueued = false;
            ApplyMemoryTarget();
        });
    }

    private void ApplyMemoryTarget()
    {
        if (appliedMemoryTarget == lowMemoryRequested)
            return;
        try
        {
            if (CoreWebView2 is { } browser)
            {
                browser.MemoryUsageTargetLevel = lowMemoryRequested
                    ? CoreWebView2MemoryUsageTargetLevel.Low : CoreWebView2MemoryUsageTargetLevel.Normal;
                appliedMemoryTarget = lowMemoryRequested;
            }
        }
        catch (Exception error) when (error is InvalidOperationException or NotImplementedException or
            System.Runtime.InteropServices.COMException)
        {
            // Older runtimes and a renderer that is shutting down may reject the hint.
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            memoryTimer.Dispose();
            if (memoryOwner is not null)
            {
                memoryOwner.Activated -= MemoryOwnerActivated;
                memoryOwner.Deactivate -= MemoryOwnerDeactivated;
                memoryOwner.Resize -= MemoryOwnerChanged;
                memoryOwner.VisibleChanged -= MemoryOwnerChanged;
                memoryOwner = null;
            }
            quoteImages.Clear();
            inlineResources.Clear();
            documentReady?.TrySetResult(false);
            documentPrepared?.TrySetResult(false);
            documentPainted?.TrySetResult(false);
            loadingCover?.Dispose();
        }
        base.Dispose(disposing);
    }

    private static async Task ApplyColorSchemeAsync(CoreWebView2 browser)
    {
        browser.Profile.PreferredColorScheme = CoreWebView2PreferredColorScheme.Light;
        await browser.CallDevToolsProtocolMethodAsync("Emulation.setEmulatedMedia", JsonSerializer.Serialize(new
        {
            features = new[] { new { name = "prefers-color-scheme", value = "light" } }
        }));
    }

    private ContextMenuStrip? previewMenu;

    private byte[]? GetQuoteImage(string source) =>
        inlineResources.GetValueOrDefault(source)?.Bytes ?? GetDownloadedImage(source)?.Bytes;

    public InlineMailImage? GetInlineQuoteImage(string source)
    {
        if (GetDownloadedImage(source) is not { } image ||
            !ComposeHtmlQuote.IsSupportedImage(image.MediaType))
            return null;
        return new(MimeKit.Utils.MimeUtils.GenerateMessageId(), image.MediaType, image.Bytes, source);
    }

    private (byte[] Bytes, string MediaType)? GetDownloadedImage(string source) =>
        allowRemoteImages && Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
        quoteImages.TryGetValue(uri, out var image) ? image : null;

    internal async Task ShowFindAsync(string term = "")
    {
        if (IsDisposed || CoreWebView2 is not { } core)
            return;
        try
        {
            var options = core.Environment.CreateFindOptions();
            options.FindTerm = term;
            options.ShouldHighlightAllMatches = true;
            options.SuppressDefaultFindDialog = false;
            await core.Find.StartAsync(options).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            // Some runtimes show the Find bar but leave StartAsync pending when there are no matches.
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            if (!IsDisposed)
                ThemedPopup.Show(FindForm(), "Find is unavailable while this preview is loading. Please try again.", "Find in email");
        }
    }

    internal void ApplyScrollbarTheme(bool dark)
    {
        darkScrollbars = dark;
        _ = RefreshScrollbarThemeAsync();
    }

    private async Task RefreshScrollbarThemeAsync()
    {
        if (IsDisposed || CoreWebView2 is not { } core)
            return;
        string color = darkScrollbars ? "#aabcd6 #202939" : "#4c617e #eff4fb";
        try
        {
            await core.ExecuteScriptAsync($"document.documentElement.style.setProperty('scrollbar-color', '{color}', 'important');");
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException or ObjectDisposedException)
        {
            // Closing or navigating a preview can invalidate its browser while the theme changes.
        }
    }

    public void ClearDisplay() => ResetDisplay(keepVisible: false);

    private void ResetDisplay(bool keepVisible)
    {
        ++displayVersion;
        previewMenu?.Close();
        allowRemoteImages = false;
        allowInlineImages = false;
        quoteImages.Clear();
        inlineResources.Clear();
        quoteImageBytes = 0;
        if (!keepVisible)
            Hide();
        loadingCover?.Hide();
        documentReady?.TrySetResult(false);
        documentPrepared?.TrySetResult(false);
        documentPainted?.TrySetResult(false);
        try
        {
            CoreWebView2?.Stop();
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // The renderer can be unavailable during shutdown or after a browser failure.
        }
    }

    public async Task<bool> DisplayAsync(MailContent content, bool showRemoteImages, bool showInlineImages = false,
        bool preserveDisplay = false)
    {
        bool keepVisible = preserveDisplay && Visible && loadingCover is not { Visible: true };
        ResetDisplay(keepVisible);
        if (!keepVisible)
            CoverInitialRender();
        SetMemoryTarget(false);
        int version = displayVersion;
        if (!await navigationGate.WaitAsync(TimeSpan.FromSeconds(30)))
            return false;
        bool showingDocument = false;
        try
        {
            if (IsDisposed || version != displayVersion)
                return false;

            await (initialization ??= InitializeBrowserAsync()).WaitAsync(TimeSpan.FromSeconds(15));
            if (IsDisposed || version != displayVersion)
                return false;

            string target = $"http://{PreviewHost}/{Guid.NewGuid():N}";
            navigationTarget = target;
            allowRemoteImages = showRemoteImages;
            allowInlineImages = showInlineImages;
            // Parsing and rewriting large HTML messages must not block the UI
            // shared by the inbox, composer and all pop-out preview windows.
            var prepared = await Task.Run(() => PrepareDocument(content, showRemoteImages, showInlineImages, target));
            if (IsDisposed || version != displayVersion)
                return false;
            foreach (var (url, resource) in prepared.Resources)
                inlineResources.Add(url, resource);
            navigationDocument = prepared.Document;
            documentReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
            documentPrepared = new(TaskCreationOptions.RunContinuationsAsynchronously);
            documentPainted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            CoreWebView2.Navigate(navigationTarget);
            bool[] readiness = await Task.WhenAll(documentReady.Task, documentPainted.Task).WaitAsync(TimeSpan.FromSeconds(10));
            bool loaded = readiness.All(value => value);
            if (!loaded || IsDisposed || version != displayVersion)
                return false;

            Show();
            loadingCover?.Hide();
            showingDocument = true;
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or
            System.Runtime.InteropServices.COMException or WebView2RuntimeNotFoundException or
            IOException or UnauthorizedAccessException or TimeoutException)
        {
            if (initialization?.IsFaulted == true)
                initialization = null;
            return false;
        }
        finally
        {
            documentPrepared?.TrySetResult(false);
            documentReady?.TrySetResult(false);
            documentPainted?.TrySetResult(false);
            documentReady = null;
            documentPrepared = null;
            documentPainted = null;
            navigationId = null;
            navigationTarget = null;
            navigationDocument = null;
            if (!showingDocument)
            {
                if (version == displayVersion)
                {
                    Hide();
                    loadingCover?.Hide();
                }
                allowRemoteImages = allowInlineImages = false;
                inlineResources.Clear();
            }
            navigationGate.Release();
        }
    }

    private static (byte[] Document, Dictionary<string, InlineMailImage> Resources) PrepareDocument(
        MailContent content, bool showRemoteImages, bool showInlineImages, string target)
    {
        var resources = new Dictionary<string, InlineMailImage>(StringComparer.Ordinal);
        string html = content.Html ?? "";
        if ((showRemoteImages || showInlineImages) && content.InlineImages is { Count: > 0 })
        {
            var resourceUrls = new Dictionary<InlineMailImage, string>(ReferenceEqualityComparer.Instance);
            html = content.HtmlWithInlineImages(image =>
            {
                if (!resourceUrls.TryGetValue(image, out var url))
                {
                    url = $"{target}/image/{resourceUrls.Count}";
                    resourceUrls.Add(image, url);
                    resources.Add(url, image);
                }
                return url;
            }) ?? html;
        }
        return (Encoding.UTF8.GetBytes(BuildDocument(html, showRemoteImages)), resources);
    }

    private async Task InitializeBrowserAsync()
    {
        string dataPath = customDataFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Lit3Mail", "HtmlPreview");
        var pending = customDataFolder is null
            ? sharedEnvironment ??= CoreWebView2Environment.CreateAsync(userDataFolder: dataPath)
            : CoreWebView2Environment.CreateAsync(userDataFolder: dataPath);
        CoreWebView2Environment environment;
        try { environment = await pending; }
        catch
        {
            if (ReferenceEquals(sharedEnvironment, pending))
                sharedEnvironment = null;
            throw;
        }
        if (IsDisposed)
            return;
        var options = environment.CreateCoreWebView2ControllerOptions();
        options.IsInPrivateModeEnabled = true;
        await EnsureCoreWebView2Async(environment, options);
        if (IsDisposed) return;
        var core = CoreWebView2;
        AttachMemoryOwner();
        SetMemoryTarget(lowMemoryRequested);
        await ApplyColorSchemeAsync(core);
        var settings = core.Settings;
        settings.IsScriptEnabled = true; // The document CSP blocks sender scripts.
        settings.AreHostObjectsAllowed = false;
        settings.IsWebMessageEnabled = true;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        core.WebMessageReceived += (_, e) =>
        {
            if (e.Source != core.Source || !Uri.TryCreate(e.Source, UriKind.Absolute, out var page) ||
                page.Host != PreviewHost)
                return;

            if (JsonSerializer.Deserialize<string>(e.WebMessageAsJson) is not { } message)
                return;

            int version = displayVersion;
            const string menuPrefix = "preview-menu:";
            if (message == "preview-painted")
            {
                if (e.Source == navigationTarget)
                    documentPainted?.TrySetResult(true);
            }
            else if (message == "save-email")
                BeginInvoke(() => SaveEmailRequested?.Invoke(this, EventArgs.Empty));
            else if (message == "find-preview")
                BeginInvoke(() => _ = ShowFindAsync());
            else if (message == "dismiss-preview-menu")
                BeginInvoke(() =>
                {
                    previewMenu?.Close();
                    PreviewPointerPressed?.Invoke(this, EventArgs.Empty);
                });
            else if (message.StartsWith(menuPrefix, StringComparison.Ordinal))
            {
                if (JsonSerializer.Deserialize<string?[]>(message[menuPrefix.Length..]) is [var selection, var source, var link])
                {
                    Point location = Cursor.Position;
                    BeginInvoke(() => ShowPreviewMenu(selection, source, link, version, location));
                }
            }
            else if (allowRemoteImages)
                UseImage(message, version, save: false);
        };
        settings.AreDevToolsEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsStatusBarEnabled = true;
        settings.IsBuiltInErrorPageEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsGeneralAutofillEnabled = false;

        core.NavigationStarting += (_, e) =>
        {
            if (documentReady is not null && navigationId is null && e.Uri == navigationTarget)
                navigationId = e.NavigationId;
            else
            {
                e.Cancel = true;
                OpenClickedLink(e.Uri, e.IsUserInitiated && !e.IsRedirected);
            }
        };
        core.DOMContentLoaded += async (_, e) =>
        {
            if (e.NavigationId != navigationId || documentReady is not { } ready ||
                documentPrepared is not { } prepared)
                return;

            try
            {
                await RefreshScrollbarThemeAsync();
                await core.ExecuteScriptAsync("""
                    // Only replace text nodes. Keep sender links and attributes intact.
                    const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
                    const candidates = [];
                    while (walker.nextNode()) {
                        const node = walker.currentNode;
                        if (/\b(?:https?:\/\/|www\.)/i.test(node.data) &&
                            !node.parentElement.closest('a,script,style,textarea,select,button,svg,code'))
                            candidates.push(node);
                    }
                    for (const node of candidates) {
                        const fragment = document.createDocumentFragment();
                        let start = 0;
                        for (const match of node.data.matchAll(/(?<![\w@./])(?:https?:\/\/|www\.)[^\s<>"']+/gi)) {
                            let label = match[0].replace(/[.,;:!?\]}]+$/, '');
                            let extra = label.split(')').length - label.split('(').length;
                            while (extra-- > 0 && label.endsWith(')')) label = label.slice(0, -1);
                            let url;
                            try { url = new URL(/^www\./i.test(label) ? 'https://' + label : label); }
                            catch { continue; }
                            if (!url.hostname || url.username || url.password) continue;
                            const anchor = document.createElement('a');
                            anchor.href = url.href;
                            anchor.textContent = label;
                            fragment.append(node.data.slice(start, match.index), anchor);
                            start = match.index + label.length;
                        }
                        if (start) {
                            fragment.append(node.data.slice(start));
                            node.replaceWith(fragment);
                        }
                    }
                    // Some email templates explicitly reset all body spacing.
                    // Restore a small reading inset only when none remains.
                    const bodyStyle = getComputedStyle(document.body);
                    if (['Top', 'Right', 'Bottom', 'Left'].every(side =>
                        parseFloat(bodyStyle['padding' + side]) === 0 &&
                        parseFloat(bodyStyle['margin' + side]) === 0)) {
                        document.body.style.setProperty('padding', '16px', 'important');
                        document.body.style.setProperty('box-sizing', 'border-box', 'important');
                    }
                    document.addEventListener('keydown', event => {
                        if (event.ctrlKey && !event.altKey && !event.shiftKey && event.key.toLowerCase() === 's') {
                            event.preventDefault();
                            chrome.webview.postMessage('save-email');
                            return;
                        }
                        if (event.ctrlKey && !event.altKey && !event.shiftKey && event.key.toLowerCase() === 'f') {
                            event.preventDefault();
                            chrome.webview.postMessage('find-preview');
                            return;
                        }
                        if (event.ctrlKey && !event.altKey && !event.shiftKey &&
                            event.key.toLowerCase() === 'c' && globalThis.lit3mailSelectedImage &&
                            !getSelection()?.toString()) {
                            event.preventDefault();
                            chrome.webview.postMessage(globalThis.lit3mailSelectedImage);
                        }
                    });
                    document.addEventListener('pointerdown', event => {
                        chrome.webview.postMessage('dismiss-preview-menu');
                    }, true);
                    document.addEventListener('contextmenu', event => {
                        event.preventDefault();
                        const image = event.target.closest?.('img');
                        const selection = getSelection()?.toString() ?? '';
                        const source = image?.naturalWidth ? image.currentSrc : null;
                        const link = event.target.closest?.('a[href], area[href]')?.href ?? null;
                        chrome.webview.postMessage('preview-menu:' + JSON.stringify([selection, source, link]));
                    }, true);
                    // Keep the sender's exact sizing rules, including responsive styles, for the second click.
                    const expandedImages = new WeakMap();
                    const canExpand = image => image.naturalWidth > 0 && image.naturalHeight > 0 &&
                        (image.naturalWidth > image.width || image.naturalHeight > image.height);
                    let hoveredElement, hoverStyle;
                    function restoreStyle(element, original) {
                        // Flush pending CSSOM changes before removing a temporary inline style.
                        if (original === null) {
                            element.getAttribute('style');
                            element.removeAttribute('style');
                        } else element.setAttribute('style', original);
                    }
                    function restoreCursor() {
                        if (!hoveredElement) return;
                        restoreStyle(hoveredElement, hoverStyle);
                        hoveredElement = null;
                    }
                    function showHoverCursor(element) {
                        restoreCursor();
                        const zoom = element.matches('img') && !expandedImages.has(element) && canExpand(element);
                        // Check the hovered child's computed style, including inherited and :hover rules.
                        if (!zoom && (!element.closest('a:any-link') ||
                            !['auto', 'default', 'text'].includes(getComputedStyle(element).cursor))) return;
                        hoveredElement = element;
                        hoverStyle = element.getAttribute('style');
                        element.style.setProperty('cursor', zoom ? 'zoom-in' : 'pointer', 'important');
                    }
                    document.addEventListener('pointerover', event => showHoverCursor(event.target));
                    document.addEventListener('pointerout', restoreCursor);
                    document.addEventListener('click', event => {
                        const image = event.target.closest?.('img');
                        globalThis.lit3mailSelectedImage = image?.naturalWidth ? image.currentSrc : null;
                        if (globalThis.lit3mailSelectedImage) {
                            getSelection()?.removeAllRanges();
                            event.preventDefault();
                            restoreCursor();
                            if (expandedImages.has(image)) {
                                const original = expandedImages.get(image);
                                expandedImages.delete(image);
                                restoreStyle(image, original);
                                if (image.matches(':hover')) showHoverCursor(image);
                            } else if (canExpand(image)) {
                                expandedImages.set(image, image.getAttribute('style'));
                                for (const [name, value] of Object.entries({
                                    width: image.naturalWidth + 'px', height: image.naturalHeight + 'px',
                                    'max-width': 'none', 'max-height': 'none', 'box-sizing': 'content-box',
                                    'flex-shrink': '0', cursor: 'zoom-out'
                                })) image.style.setProperty(name, value, 'important');
                            }
                        }
                    });
                    requestAnimationFrame(() => requestAnimationFrame(() => {
                        chrome.webview.postMessage('preview-painted');
                    }));
                    """);
                prepared.TrySetResult(true);
                if (await HasVisibleBodyAsync())
                    ready.TrySetResult(true);
            }
            catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                prepared.TrySetResult(false);
                ready.TrySetResult(false);
            }
        };
        core.NavigationCompleted += async (_, e) =>
        {
            if (e.NavigationId != navigationId || documentReady is not { } ready || ready.Task.IsCompleted ||
                documentPrepared is not { } prepared)
                return;
            try
            {
                ready.TrySetResult(e.IsSuccess && await prepared.Task && await HasVisibleBodyAsync());
            }
            catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                ready.TrySetResult(false);
            }
        };

        async Task<bool> HasVisibleBodyAsync() => await core.ExecuteScriptAsync("""
            (() => {
                const body = document.body;
                const visible = element => element.checkVisibility?.({ opacityProperty: true, visibilityProperty: true })
                    ?? element.getClientRects().length > 0;
                if (!body)
                    return false;
                return Boolean((visible(body) && body.innerText.trim()) ||
                    [...body.querySelectorAll('img, svg, table, hr')].some(element => visible(element) &&
                        element.getBoundingClientRect().height > 0 &&
                        (element.tagName !== 'IMG' || element.naturalWidth > 0)));
            })()
            """) == "true";
        core.FrameNavigationStarting += (_, e) => e.Cancel = true;
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            OpenClickedLink(e.Uri, e.IsUserInitiated);
        };
        core.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        core.DownloadStarting += (_, e) => e.Cancel = true;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebResourceRequested += async (_, e) =>
        {
            if (e.ResourceContext == CoreWebView2WebResourceContext.Document &&
                e.Request.Uri == navigationTarget && navigationDocument is { } document)
            {
                string imageSources = allowRemoteImages ? "data: https: http:" : allowInlineImages ? "data:" : "'none'";
                if (inlineResources.Count > 0)
                    imageSources += " 'self'";
                string remoteSources = allowRemoteImages ? " https: http:" : "";
                string fontSources = allowRemoteImages ? "https: http:" : "'none'";
                string policy = $"default-src 'none'; script-src 'none'; style-src 'unsafe-inline'{remoteSources}; " +
                    $"font-src {fontSources}; img-src {imageSources}; " +
                    "base-uri 'none'; form-action 'none'; frame-src 'none'";
                e.Response = environment.CreateWebResourceResponse(new MemoryStream(document, writable: false), 200, "OK",
                    $"Content-Type: text/html; charset=utf-8\r\nContent-Security-Policy: {policy}\r\n" +
                    "Cache-Control: no-store\r\nReferrer-Policy: no-referrer");
            }
            else if (e.ResourceContext == CoreWebView2WebResourceContext.Image &&
                inlineResources.TryGetValue(e.Request.Uri, out var inline))
            {
                e.Response = environment.CreateWebResourceResponse(new MemoryStream(inline.Bytes, writable: false), 200, "OK",
                    $"Content-Type: {inline.MediaType}\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff");
            }
            else if (!CanLoadResource(e.Request.Uri, e.ResourceContext, allowRemoteImages, allowInlineImages))
                e.Response = environment.CreateWebResourceResponse(null, 403, "Blocked", "");
            else if (GetRemoteResourceType(e.ResourceContext) is { } resource &&
                Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri) && RemoteMailImages.IsWebImageUrl(uri))
            {
                int version = displayVersion;
                var deferral = e.GetDeferral();
                MemoryStream? pendingBody = null;
                try
                {
                    e.Response = environment.CreateWebResourceResponse(null, 403, "Blocked", "");
                    if (await RemoteMailImages.DownloadAsync(uri, resource) is { } download)
                    {
                        pendingBody = download.Body;
                        if (!IsDisposed && version == displayVersion && allowRemoteImages)
                        {
                            if (resource == RemoteMailResource.Image)
                            {
                                byte[] bytes = PreviewImageBuffers.Share(download.Body.ToArray());
                                download.Body.Dispose();
                                // The response and quote cache read the same immutable bytes.
                                pendingBody = new MemoryStream(bytes, writable: false);
                                if (!quoteImages.ContainsKey(uri) && bytes.Length <= MaxQuoteImageBytes - quoteImageBytes)
                                {
                                    quoteImages.Add(uri, (bytes, download.MediaType));
                                    quoteImageBytes += bytes.Length;
                                }
                            }
                            e.Response = environment.CreateWebResourceResponse(pendingBody, 200, "OK",
                                $"Content-Type: {download.MediaType}\r\nCache-Control: no-store\r\n" +
                                "X-Content-Type-Options: nosniff\r\nAccess-Control-Allow-Origin: *");
                            pendingBody = null;
                        }
                    }
                }
                catch (Exception error) when (error is System.Net.Http.HttpRequestException or IOException or
                    OperationCanceledException or UriFormatException or InvalidOperationException or
                    System.Runtime.InteropServices.COMException) { }
                finally
                {
                    pendingBody?.Dispose();
                    deferral.Complete();
                }
            }
        };
    }

    internal static Uri? GetClickedWebLink(string address, bool userInitiated) =>
        userInitiated && Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
        uri.Scheme is "https" or "http" && uri.Host.Length > 0 &&
        !string.Equals(uri.Host, PreviewHost, StringComparison.OrdinalIgnoreCase) ? uri : null;

    private void OpenClickedLink(string address, bool userInitiated) =>
        OpenClickedLink(this, address, userInitiated, OpenMailtoRequested);

    internal static void OpenClickedLink(Control owner, string address, bool userInitiated, Action<string>? openMailto)
    {
        if (address.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            address = "https://" + address;
        if (userInitiated && address.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            owner.PostIfHandleAvailable(() => openMailto?.Invoke(address));
            return;
        }
        if (GetClickedWebLink(address, userInitiated) is not { } link)
            return;
        owner.PostIfHandleAvailable(() =>
        {
            try
            {
                using var browser = Process.Start(new ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                ThemedPopup.Show(owner.FindForm(), "Could not open the link in your default browser.", "Lit3Mail");
            }
        });
    }

    private void ShowPreviewMenu(string? selection, string? source, string? link, int version, Point location)
    {
        if (IsDisposed || version != displayVersion)
            return;

        previewMenu?.Close();
        var menu = previewMenu = new ContextMenuStrip();
        menu.Items.Add("Copy", null, (_, _) =>
        {
            if (version == displayVersion && !string.IsNullOrEmpty(selection))
            {
                try { Clipboard.SetText(selection); }
                catch (System.Runtime.InteropServices.ExternalException)
                {
                    ThemedPopup.Show(FindForm(), "Could not copy the selected text.", "Lit3Mail");
                }
            }
        }).Enabled = !string.IsNullOrEmpty(selection);
        menu.Items.Add("Find...", null, (_, _) => BeginInvoke(() => _ = ShowFindAsync()));
        if (SaveEmailRequested is not null)
            menu.Items.Add(new ToolStripMenuItem("Export mail...", null,
                (_, _) => SaveEmailRequested?.Invoke(this, EventArgs.Empty)) { ShortcutKeyDisplayString = "Ctrl+S" });
        if (!string.IsNullOrWhiteSpace(link))
        {
            menu.Items.Add("Copy link", null, (_, _) =>
            {
                if (version != displayVersion)
                    return;
                try { Clipboard.SetText(link); }
                catch (System.Runtime.InteropServices.ExternalException)
                {
                    ThemedPopup.Show(FindForm(), "Could not copy the link.", "Lit3Mail");
                }
            });
        }
        if (allowRemoteImages && source is not null)
        {
            menu.Items.Add("Copy image", null, (_, _) => BeginInvoke(() => UseImage(source, version, save: false)));
            menu.Items.Add("Save image as...", null, (_, _) => BeginInvoke(() => UseImage(source, version, save: true)));
        }
        menu.Closed += (_, _) =>
        {
            previewMenu = null;
            BeginInvoke(() => menu.Dispose());
        };
        menu.Show(this, PointToClient(location));
    }

    private void UseImage(string source, int version, bool save)
    {
        if (IsDisposed || !allowRemoteImages || version != displayVersion)
            return;

        try
        {
            byte[]? bytes = GetQuoteImage(source);
            if (bytes is null && source.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            {
                int separator = source.IndexOf(',');
                if (separator > 0 && source[..separator].EndsWith(";base64", StringComparison.OrdinalIgnoreCase) &&
                    source.Length - separator <= MaxQuoteImageBytes * 4L / 3 + 4)
                    bytes = Convert.FromBase64String(source[(separator + 1)..]);
            }

            if (bytes is null)
                throw new InvalidOperationException("The image data is unavailable.");

            using var stream = new MemoryStream(bytes, writable: false);
            using var image = Image.FromStream(stream);
            if (save)
            {
                using var dialog = new SaveFileDialog
                {
                    Title = "Save image", FileName = "image.png", Filter = "PNG image (*.png)|*.png",
                    RestoreDirectory = true
                };
                if (dialog.ShowDialog(ThemedPopup.GetDialogOwner(FindForm())) == DialogResult.OK)
                    image.Save(dialog.FileName, System.Drawing.Imaging.ImageFormat.Png);
            }
            else
            {
                using var bitmap = new Bitmap(image);
                Clipboard.SetImage(bitmap);
            }
        }
        catch (Exception error) when (error is ArgumentException or FormatException or InvalidOperationException or
            IOException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException)
        {
            ThemedPopup.Show(FindForm(), save ? "Could not save the image." : "Could not copy the image.", "Lit3Mail");
        }
    }

    internal static bool CanLoadResource(string address, CoreWebView2WebResourceContext context, bool allowRemoteImages,
        bool allowInlineImages = false)
    {
        if (address == "about:blank")
            return true;
        if (GetRemoteResourceType(context) is null || !Uri.TryCreate(address, UriKind.Absolute, out var uri))
            return false;

        return uri.Scheme == "data" ? context == CoreWebView2WebResourceContext.Image && (allowInlineImages || allowRemoteImages) :
            allowRemoteImages && !uri.Host.Equals(PreviewHost, StringComparison.OrdinalIgnoreCase) &&
            RemoteMailImages.IsWebImageUrl(uri);
    }

    private static RemoteMailResource? GetRemoteResourceType(CoreWebView2WebResourceContext context) =>
        context switch
        {
            CoreWebView2WebResourceContext.Image => RemoteMailResource.Image,
            CoreWebView2WebResourceContext.Stylesheet => RemoteMailResource.Stylesheet,
            CoreWebView2WebResourceContext.Font => RemoteMailResource.Font,
            _ => null
        };

    internal static bool IsStylesheetLink(HtmlTagToken tag) =>
        tag.Id == HtmlTagId.Link && !tag.IsEndTag &&
        tag.Attributes.Any(attribute => attribute.Name.Equals("rel", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(attribute.Value?.Trim(), "stylesheet", StringComparison.OrdinalIgnoreCase));

    internal static string BuildDocument(string html, bool allowRemoteContent = false)
    {
        using var writer = new StringWriter();
        writer.Write("""
            <!doctype html><html><head><meta charset="utf-8">
            <meta name="referrer" content="no-referrer">
            <style>
            html { background-color: white; color: black; color-scheme: light; }
            body { font-family: 'Segoe UI', sans-serif; overflow-wrap: anywhere; margin: 0; padding: 16px; box-sizing: border-box; }
            img { max-width: 100%; }
            </style>
            """);
        writer.Write("</head>");

        using var reader = new StringReader(html);
        var tokenizer = new HtmlTokenizer(reader);
        while (tokenizer.ReadNextToken(out var token))
        {
            // Remove sender directives such as preconnect, refresh, and base URL changes.
            if (token is HtmlTagToken { Id: HtmlTagId.Link or HtmlTagId.Meta or HtmlTagId.Base } tag &&
                !(allowRemoteContent && IsStylesheetLink(tag)))
                continue;
            token.WriteTo(writer);
        }
        return writer.ToString();
    }
}




