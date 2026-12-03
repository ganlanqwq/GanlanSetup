using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Win32;

namespace GanlanSetup
{
    /// <summary>The WebView2 DLLs are resources of this exe: extract them to a temp folder and let .NET load them from there.</summary>
    static class WebViewLoader
    {
        static readonly string[] Files = { "Microsoft.Web.WebView2.Core.dll", "Microsoft.Web.WebView2.Wpf.dll", "WebView2Loader.dll" };
        static string _dir;

        public static void Extract(string dir)
        {
            Directory.CreateDirectory(dir);
            foreach (string name in Files)
            {
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
                using (var f = new FileStream(Path.Combine(dir, name), FileMode.Create, FileAccess.Write))
                    s.CopyTo(f);
            }
            _dir = dir;
            AppDomain.CurrentDomain.AssemblyResolve += (sender, e) =>
            {
                string path = Path.Combine(_dir, new AssemblyName(e.Name).Name + ".dll");
                return File.Exists(path) ? Assembly.LoadFrom(path) : null;
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool RuntimeAvailable()
        {
            try
            {
                CoreWebView2Environment.SetLoaderDllFolderPath(_dir);
                return !string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString());
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    static class Mime
    {
        public static string Of(string path)
        {
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".html": case ".htm": return "text/html; charset=utf-8";
                case ".css": return "text/css; charset=utf-8";
                case ".js": case ".mjs": return "text/javascript; charset=utf-8";
                case ".json": return "application/json; charset=utf-8";
                case ".txt": case ".md": return "text/plain; charset=utf-8";
                case ".svg": return "image/svg+xml";
                case ".png": case ".apng": return "image/png";
                case ".jpg": case ".jpeg": return "image/jpeg";
                case ".gif": return "image/gif";
                case ".webp": return "image/webp";
                case ".avif": return "image/avif";
                case ".ico": return "image/x-icon";
                case ".mp4": return "video/mp4";
                case ".webm": return "video/webm";
                case ".ogg": case ".ogv": return "video/ogg";
                case ".mp3": return "audio/mpeg";
                case ".wav": return "audio/wav";
                case ".woff": return "font/woff";
                case ".woff2": return "font/woff2";
                case ".ttf": return "font/ttf";
                case ".otf": return "font/otf";
                default: return "application/octet-stream";
            }
        }
    }

    static class Json
    {
        static readonly JavaScriptSerializer Serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 256 };

        public static string Serialize(object value) => Serializer.Serialize(value);

        public static Dictionary<string, object> Parse(string json) =>
            Serializer.DeserializeObject(json) as Dictionary<string, object> ?? new Dictionary<string, object>();
    }

    /// <summary>
    /// The setup window: no system title bar, one WebView2 filling it, the whole UI is a web page from the APP section.
    /// The page is loaded from https://setup.ganlansetup/; requests are answered here from the bundle, no local server.
    /// </summary>
    sealed class HostWindow : Window, IHost
    {
        public const string Origin = "https://setup.ganlansetup/";

        readonly SetupController _controller;
        readonly Bundle _bundle;
        readonly WebView2 _web;
        readonly bool _devTools;
        readonly string _capture = Env.Current.CapturePath;
        bool _revealed, _capturing;

        /// <summary>Corner radius in 96-DPI pixels (Win10 clips the window; the page draws the 1px border).</summary>
        const double CornerRadiusPx = 8;

        public HostWindow(SetupController controller, Bundle bundle, string userDataFolder, bool devTools)
        {
            _controller = controller;
            _bundle = bundle;
            _devTools = devTools;
            controller.Window = this;

            System.Drawing.Color page = PageColor(bundle.Config);
            Title = Strings.T(controller.IsUninstall ? "title.uninstall" : "title.setup");
            Width = bundle.Config.WindowWidth;
            Height = bundle.Config.WindowHeight;
            ResizeMode = ResizeMode.CanMinimize;
            WindowStyle = WindowStyle.None;
            // moved to the screen centre once the page has loaded, so no white flash first
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -32000;
            Top = -32000;
            Background = new SolidColorBrush(Color.FromRgb(page.R, page.G, page.B));
            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = 0,
                ResizeBorderThickness = new Thickness(0),
                GlassFrameThickness = new Thickness(0, 0, 0, 1),   // lets the system draw the window shadow
                CornerRadius = new CornerRadius(0),
                UseAeroCaptionButtons = false,
            });

            _web = new WebView2
            {
                DefaultBackgroundColor = page,
                CreationProperties = new CoreWebView2CreationProperties
                {
                    UserDataFolder = userDataFolder,
                    Language = Strings.Lang,
                },
            };
            Content = _web;
            if (_capture != null)
            {
                // capture mode: invisible to the user (off-screen, no focus, no taskbar button), but still painting
                ShowActivated = false;
                ShowInTaskbar = false;
                _web.CreationProperties.AdditionalBrowserArguments =
                    "--disable-features=CalculateNativeWinOcclusion --disable-backgrounding-occluded-windows";
                var giveUp = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
                giveUp.Tick += (s, e) =>
                {
                    giveUp.Stop();
                    _controller.ExitCode = Program.ExitFailed;
                    _controller.ForceClose();
                };
                giveUp.Start();
            }

            // rounded corners: Windows 11 draws them (anti-aliased, with shadow); Windows 10 clips with SetWindowRgn
            SourceInitialized += (s, e) =>
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (Native.IsWindows11)
                {
                    int round = Native.DWMWCP_ROUND;
                    Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
                    return;
                }
                Native.RoundWindow(hwnd, CornerRadiusPx);
                HwndSource.FromHwnd(hwnd).AddHook((IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
                {
                    if (msg == Native.WM_SIZE) Native.RoundWindow(h, CornerRadiusPx);
                    return IntPtr.Zero;
                });
            };
            Loaded += OnLoaded;
            Closing += (s, e) =>
            {
                if (!_controller.CanClose)
                {
                    e.Cancel = true;
                    _controller.RequestClose();
                }
            };
            Closed += (s, e) => _web.Dispose();

            // show the window even if the page never loads (at most 3 s)
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                Reveal();
            };
            timer.Start();
        }

        /// <summary>Background before the page paints: ui.theme.colors.bg (alias background), else #1C1D20 for dark, #FFFFFF for light.</summary>
        static System.Drawing.Color PageColor(AppConfig config)
        {
            var theme = AppConfig.Obj(config.Ui, "theme");
            var colors = AppConfig.Obj(theme, "colors");
            string custom = AppConfig.Str(colors, "bg", null) ?? AppConfig.Str(colors, "background", null);
            if (custom != null && custom.StartsWith("#") && (custom.Length == 7 || custom.Length == 4))
            {
                try
                {
                    string hex = custom.Length == 4 ? new string(new[] { custom[1], custom[1], custom[2], custom[2], custom[3], custom[3] }) : custom.Substring(1);
                    int rgb = int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    return System.Drawing.Color.FromArgb(255, (rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
                }
                catch (Exception)
                {
                }
            }
            string mode = AppConfig.Str(theme, "mode", "light");
            bool dark = mode == "dark" || (mode == "auto" && WindowsUsesDarkApps());
            return dark ? System.Drawing.Color.FromArgb(255, 0x1C, 0x1D, 0x20) : System.Drawing.Color.FromArgb(255, 0xFF, 0xFF, 0xFF);
        }

        static bool WindowsUsesDarkApps()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        async void OnLoaded(object sender, RoutedEventArgs e)
        {
            try
            {
                await _web.EnsureCoreWebView2Async();
            }
            catch (Exception ex)
            {
                Reveal();
                MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
                _controller.ForceClose();
                return;
            }

            CoreWebView2 core = _web.CoreWebView2;
            CoreWebView2Settings settings = core.Settings;
            settings.AreDevToolsEnabled = _devTools;
            settings.AreDefaultContextMenusEnabled = _devTools;
            settings.AreBrowserAcceleratorKeysEnabled = _devTools;
            settings.IsZoomControlEnabled = false;
            settings.IsStatusBarEnabled = false;
            settings.IsGeneralAutofillEnabled = false;
            settings.IsPasswordAutosaveEnabled = false;
            TrySet(() => settings.IsPinchZoomEnabled = false);
            TrySet(() => settings.IsSwipeNavigationEnabled = false);
            // elements marked app-region: drag act as the title bar (move the window, system menu on right click)
            NativeDrag = TrySet(() => settings.IsNonClientRegionSupportEnabled = true);

            core.AddWebResourceRequestedFilter(Origin + "*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnResource;
            core.WebMessageReceived += OnMessage;
            core.NewWindowRequested += (s, a) =>
            {
                a.Handled = true;
                Shell.OpenUrl(a.Uri);
            };
            core.NavigationStarting += (s, a) =>
            {
                if (a.Uri.StartsWith(Origin, StringComparison.OrdinalIgnoreCase)) return;
                a.Cancel = true;
                Shell.OpenUrl(a.Uri);
            };
            core.NavigationCompleted += (s, a) => Reveal();
            core.Navigate(Origin + "setup.html");
        }

        public bool NativeDrag { get; private set; }

        static bool TrySet(Action set)
        {
            try
            {
                set();
                return true;
            }
            catch (Exception)
            {
                return false;   // the runtime is too old for this setting
            }
        }

        void Reveal()
        {
            if (_revealed || _capture != null) return;
            _revealed = true;
            Rect area = SystemParameters.WorkArea;
            Left = area.Left + Math.Max(0, (area.Width - Width) / 2);
            Top = area.Top + Math.Max(0, (area.Height - Height) / 2);
            Activate();
        }

        void OnResource(object sender, CoreWebView2WebResourceRequestedEventArgs e)
        {
            CoreWebView2Environment env = _web.CoreWebView2.Environment;
            string path = Uri.UnescapeDataString(new Uri(e.Request.Uri).AbsolutePath).TrimStart('/');
            if (path.Length == 0) path = "setup.html";
            byte[] data = _bundle.UiFile(path);
            e.Response = data == null
                ? env.CreateWebResourceResponse(null, 404, "Not Found", "Content-Type: text/plain")
                : env.CreateWebResourceResponse(new MemoryStream(data), 200, "OK",
                    "Content-Type: " + Mime.Of(path) + "\r\nCache-Control: no-store");
        }

        void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            Dictionary<string, object> message;
            try
            {
                message = Json.Parse(e.WebMessageAsJson);
            }
            catch (Exception)
            {
                return;
            }
            _controller.OnMessage(message);
            if (_capture != null && !_capturing && message.TryGetValue("type", out object type) && (type as string) == "ready")
            {
                _capturing = true;
                CaptureAndClose();
            }
        }

        /// <summary>Capture mode: let init render and the entry animation finish, save the page, quit with 0.</summary>
        async void CaptureAndClose()
        {
            try
            {
                await System.Threading.Tasks.Task.Delay(1500);
                Directory.CreateDirectory(Path.GetDirectoryName(_capture));
                using (var file = new FileStream(_capture, FileMode.Create, FileAccess.Write))
                    await _web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, file);
                _controller.ExitCode = Program.ExitOk;
            }
            catch (Exception)
            {
                _controller.ExitCode = Program.ExitFailed;
            }
            _controller.ForceClose();
        }

        /// <summary>Sends a message to the page (any thread).</summary>
        public void Send(object message)
        {
            string json = Json.Serialize(message);
            Dispatcher.BeginInvoke(new Action(() => _web.CoreWebView2?.PostWebMessageAsJson(json)));
        }

        public IntPtr Handle => new WindowInteropHelper(this).Handle;

        /// <summary>Fallback when the runtime has no app-region support: the page sends "drag" on mouse down in the title bar.</summary>
        public void DragMoveFromPage()
        {
            Native.ReleaseCapture();
            Native.SendMessageW(Handle, Native.WM_NCLBUTTONDOWN, (IntPtr)Native.HTCAPTION, IntPtr.Zero);
        }
    }
}
