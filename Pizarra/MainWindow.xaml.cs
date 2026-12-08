using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.UI.Input.Inking;   // Si el compilador no encuentra InkStroke/InkInputProcessingMode, cambia por: Microsoft.UI.Input.Inking

namespace Pizarra
{
    public sealed partial class MainWindow : Window
    {
        private enum Tool { Pen, Highlighter, Eraser, Pan }
        private enum Pattern { Blank, Squares, Dots, Lines }

        private sealed class Entry
        {
            public List<InkStroke> Added = new List<InkStroke>();
            public List<InkStroke> Removed = new List<InkStroke>();
        }

        private const double Step = 40;   // separación del fondo (px de lienzo)

        private static readonly string[] PenPalette =
            { "#000000", "#E03131", "#F08C00", "#2F9E44", "#1971C2", "#7048E8", "#FFFFFF" };
        private static readonly string[] BgPalette =
            { "#FFFFFF", "#FFF9DB", "#B5B5B5", "#DCEBFA", "#1E1E1E", "#16293D", "#1F3A2E" };

        private static readonly string DataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Pizarra");
        private static string BoardFile { get { return Path.Combine(DataDir, "board.isf"); } }
        private static string SettingsFile { get { return Path.Combine(DataDir, "settings.txt"); } }

        private Tool tool = Tool.Pen;
        private Pattern pattern = Pattern.Squares;
        private Windows.UI.Color bgColor = Hex("#FFFFFF");
        private Windows.UI.Color penColor = Hex("#000000");
        private Windows.UI.Color markerColor = Hex("#FFEB3B");
        private double size = 6;
        private DispatcherQueueTimer panTimer;

        // Transición suave del color de fondo
        private Windows.UI.Color shownBg = Hex("#FFFFFF");   // color que se muestra ahora
        private Windows.UI.Color fadeFrom;
        private DateTime fadeStart;
        private bool fading;
        private const double FadeMs = 250;

        private IntPtr hwnd;
        private bool dialogOpen;

        // ───────────── Cursor de lápiz de Windows ─────────────
        // Mientras el puntero está sobre la pizarra (Lápiz/Resaltador) se reemplaza el cursor flecha del
        // sistema por "aero_pen.cur"; al salir (o al cerrar) se restauran los cursores del usuario.
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern IntPtr LoadCursorFromFile(string fileName);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetSystemCursor(IntPtr hcur, uint id);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SystemParametersInfo(uint action, uint param, IntPtr pvParam, uint winIni);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ScreenToClient(IntPtr hWnd, ref POINT p);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(POINT p);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        private const uint OCR_NORMAL = 32512;
        private const uint SPI_SETCURSORS = 0x0057;
        private string penCursorPath;
        private bool penCursorOn;
        private DispatcherQueueTimer cursorTimer;

        // ───────────── Vista previa del grosor (con transición suave) ─────────────
        private const double PreviewMs = 150;
        private readonly SolidColorBrush previewStroke = new SolidColorBrush();
        private readonly SolidColorBrush previewBg = new SolidColorBrush();
        private bool previewInit, previewAnimating;
        private double shownThick, fromThick;
        private Windows.UI.Color shownPenC, fromPenC, shownBgC, fromBgC;
        private DateTime previewStart;

        private void UpdateSizePreview()
        {
            if (SizePreviewPath == null) return;

            if (!previewInit)   // primera vez: se fija directo, sin animar
            {
                previewInit = true;
                SizePreviewPath.Stroke = previewStroke;
                SizePreviewBox.Background = previewBg;
                shownThick = size; shownPenC = penColor; shownBgC = bgColor;
                ApplyPreview();
                return;
            }

            // Cada cambio parte desde lo que se está mostrando ahora hacia el nuevo valor
            fromThick = shownThick; fromPenC = shownPenC; fromBgC = shownBgC;
            previewStart = DateTime.UtcNow;
            if (previewAnimating) return;
            previewAnimating = true;
            CompositionTarget.Rendering += PreviewTick;
        }

        private void PreviewTick(object sender, object e)
        {
            double t = Math.Min(1.0, (DateTime.UtcNow - previewStart).TotalMilliseconds / PreviewMs);
            t = 1 - Math.Pow(1 - t, 3);   // se frena al final (ease-out)

            shownThick = fromThick + (size - fromThick) * t;
            shownPenC = Lerp(fromPenC, penColor, t);
            shownBgC = Lerp(fromBgC, bgColor, t);
            ApplyPreview();

            if (t >= 1.0)
            {
                CompositionTarget.Rendering -= PreviewTick;
                previewAnimating = false;
            }
        }

        private void ApplyPreview()
        {
            previewStroke.Color = shownPenC;
            previewBg.Color = shownBgC;
            SizePreviewPath.StrokeThickness = shownThick;
        }
        private void InstallPenCursor()
        {
            try
            {
                hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                penCursorPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Cursors", "aero_pen.cur");
                if (!File.Exists(penCursorPath)) return;

                cursorTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
                cursorTimer.Interval = TimeSpan.FromMilliseconds(40);
                cursorTimer.Tick += (s, a) => PenCursorTick();
                cursorTimer.Start();

                this.Closed += (s, a) => { cursorTimer.Stop(); RestoreCursors(); };
                AppDomain.CurrentDomain.ProcessExit += (s, a) => RestoreCursors();
            }
            catch { /* si algo falla, queda el cursor normal */ }
        }

        private void PenCursorTick()
        {
            bool want;
            try { want = PenCursorWanted(); } catch { want = false; }
            if (want == penCursorOn) return;

            if (want)
            {
                IntPtr c = LoadCursorFromFile(penCursorPath);   // SetSystemCursor consume el handle
                if (c != IntPtr.Zero && SetSystemCursor(c, OCR_NORMAL)) penCursorOn = true;
            }
            else RestoreCursors();
        }

        private void RestoreCursors()
        {
            if (!penCursorOn) return;
            SystemParametersInfo(SPI_SETCURSORS, 0, IntPtr.Zero, 0);   // recarga el esquema de cursores del usuario
            penCursorOn = false;
        }

        /// <summary>Solo sobre la pizarra, con Lápiz o Resaltador, ventana activa y sin diálogos.</summary>
        private bool PenCursorWanted()
        {
            if (!ready || dialogOpen) return false;
            if (tool != Tool.Pen && tool != Tool.Highlighter) return false;
            if (Root.XamlRoot == null) return false;
            if (GetForegroundWindow() != hwnd) return false;

            POINT pt;
            if (!GetCursorPos(out pt)) return false;
            if (GetAncestor(WindowFromPoint(pt), 2 /* GA_ROOT */) != hwnd) return false;   // otra ventana encima

            ScreenToClient(hwnd, ref pt);
            double s = Root.XamlRoot.RasterizationScale;
            var origin = Scroller.TransformToVisual(Root).TransformPoint(new Point(0, 0));
            double x = pt.X / s - origin.X, y = pt.Y / s - origin.Y;
            return x >= 0 && y >= 0 && x <= Scroller.ActualWidth && y <= Scroller.ActualHeight;
        }

        private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dlg)
        {
            dialogOpen = true;
            var presenter = Ink.InkPresenter;
            presenter.IsInputEnabled = false;

            await AnimateInkOpacity(0, 150);          // se desvanece
            Ink.Visibility = Visibility.Collapsed;    // y luego se oculta del todo
            try
            {
                return await dlg.ShowAsync();
            }
            finally
            {
                dialogOpen = false;
                Ink.Opacity = 0;
                Ink.Visibility = Visibility.Visible;
                presenter.IsInputEnabled = tool != Tool.Pan;
                _ = AnimateInkOpacity(1, 150);        // reaparece suavemente
            }
        }

        private static Windows.UI.Color Lerp(Windows.UI.Color a, Windows.UI.Color b, double t)
        {
            return Windows.UI.Color.FromArgb(255,
                (byte)Math.Round(a.R + (b.R - a.R) * t),
                (byte)Math.Round(a.G + (b.G - a.G) * t),
                (byte)Math.Round(a.B + (b.B - a.B) * t));
        }

        private void StartBgFade()
        {
            fadeFrom = shownBg;
            fadeStart = DateTime.UtcNow;
            if (fading) return;
            fading = true;
            CompositionTarget.Rendering += BgFadeTick;
        }

        private void BgFadeTick(object sender, object e)
        {
            double t = Math.Min(1.0, (DateTime.UtcNow - fadeStart).TotalMilliseconds / FadeMs);
            t = 1 - Math.Pow(1 - t, 3);   // se frena al final (ease-out)
            shownBg = Lerp(fadeFrom, bgColor, t);
            BgCanvas.Invalidate();
            if (t >= 1.0)
            {
                CompositionTarget.Rendering -= BgFadeTick;
                fading = false;
            }
        }

        private readonly Stack<Entry> undo = new Stack<Entry>();
        private readonly Stack<Entry> redo = new Stack<Entry>();
        private bool ready;
        private bool dirty;
        private bool saving;
        private bool panning;
        private Point panStart;
        private double panH, panV;

        // Pan con botón derecho
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT p);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        private bool rightPanning;
        private POINT rpStart;
        private double rpH, rpV;

        private static readonly HttpClient http = MakeHttp();
        private static HttpClient MakeHttp()
        {
            var c = new HttpClient();
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Pizarra-Updater");
            return c;
        }

        private async Task CheckForUpdateAsync()
        {
            try
            {
                const string repo = "hadocpod/Hado-Board";
                string json = await http.GetStringAsync("https://api.github.com/repos/" + repo + "/releases/latest");
                using (var doc = JsonDocument.Parse(json))
                {
                    var root = doc.RootElement;
                    string tag = root.GetProperty("tag_name").GetString().TrimStart('v', 'V');
                    Version latest;
                    if (!Version.TryParse(tag, out latest)) return;

                    var current = Assembly.GetExecutingAssembly().GetName().Version;
                    if (latest <= current) return;

                    string url = null;
                    foreach (var asset in root.GetProperty("assets").EnumerateArray())
                    {
                        string name = asset.GetProperty("name").GetString();
                        if (name.EndsWith("Setup.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            url = asset.GetProperty("browser_download_url").GetString();
                            break;
                        }
                    }
                    if (url == null) return;

                    var dlg = new ContentDialog
                    {
                        XamlRoot = Root.XamlRoot,
                        Title = "Actualización disponible",
                        Content = "Hay una versión nueva (" + tag + "). ¿Actualizar ahora?",
                        PrimaryButtonText = "Actualizar",
                        CloseButtonText = "Más tarde",
                        DefaultButton = ContentDialogButton.Primary
                    };
                    if (await ShowDialogAsync(dlg) != ContentDialogResult.Primary) return;

                    Status.Text = "Descargando actualización…";
                    string path = Path.Combine(Path.GetTempPath(), "Pizarra-Setup.exe");
                    using (var src = await http.GetStreamAsync(url))
                    using (var dst = File.Create(path))
                        await src.CopyToAsync(dst);

                    Process.Start(new ProcessStartInfo(path, "/SILENT /CLOSEAPPLICATIONS")
                    {
                        UseShellExecute = true
                    });
                    Application.Current.Exit();
                }
            }
            catch { /* sin internet o GitHub no responde: se ignora */ }
        }

        public MainWindow()
        {
            this.InitializeComponent();
            AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "board.ico"));
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(TitleBarArea);
            AppWindow.TitleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
            AppWindow.TitleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
            LoadSettings();
            shownBg = bgColor;
            AfterBackgroundChanged();
        }

        // ───────────── Inicio ─────────────
        private void Root_Loaded(object sender, RoutedEventArgs e)
        {
            var v = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            VersionText.Text = "v" + v.Major + "." + v.Minor + "." + v.Build;
            if (ready) return;

            var presenter = Ink.InkPresenter;
            presenter.InputDeviceTypes =
                Windows.UI.Core.CoreInputDeviceTypes.Pen |
                Windows.UI.Core.CoreInputDeviceTypes.Mouse;   // el toque queda libre para desplazar

            // El botón derecho no dibuja: se entrega a la app y lo usamos para desplazar
            presenter.InputProcessingConfiguration.RightDragAction =
                Microsoft.UI.Xaml.Controls.InkInputRightDragAction.LeaveUnprocessed;
            // El botón lateral del lápiz no se procesa como tinta: llega a la ventana como entrada normal
            presenter.InputConfiguration.IsPrimaryBarrelButtonInputEnabled = false;

            presenter.UnprocessedInput.PointerPressed += (s, a) => BeginRightPan();
            presenter.UnprocessedInput.PointerMoved += (s, a) => MoveRightPan();
            presenter.UnprocessedInput.PointerReleased += (s, a) => EndRightPan();
            presenter.UnprocessedInput.PointerLost += (s, a) => EndRightPan();

            presenter.StrokesCollected += (s, a) =>
            {
                undo.Push(new Entry { Added = new List<InkStroke>(a.Strokes) });
                redo.Clear();
                dirty = true;
            };
            presenter.StrokesErased += (s, a) =>
            {
                undo.Push(new Entry { Removed = new List<InkStroke>(a.Strokes) });
                redo.Clear();
                dirty = true;
            };

            foreach (var hex in PenPalette) PenColors.Children.Add(MakeSwatch(hex, PickPenColor));
            foreach (var hex in BgPalette) BgColors.Children.Add(MakeSwatch(hex, PickBgColor));

            // Pan con arrastre (herramienta Mover)
            Scroller.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(Scroller_PointerPressed), true);
            Scroller.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(Scroller_PointerMoved), true);
            Scroller.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(Scroller_PointerReleased), true);
            Scroller.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(Scroller_PointerReleased), true);
            panTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
            panTimer.Interval = TimeSpan.FromMilliseconds(8);
            panTimer.Tick += (s, a) => MoveRightPan();

            PatternBox.SelectedIndex = (int)pattern;

            //await LoadBoardAsync();
            try { File.Delete(BoardFile); } catch { }

            ready = true;
            ApplyTool();
            BgCanvas.Invalidate();
            CenterView();
            _ = CheckForUpdateAsync();

            InstallPenCursor();
        }

        private Task AnimateInkOpacity(double to, double ms)
        {
            var tcs = new TaskCompletionSource<bool>();
            var anim = new DoubleAnimation
            {
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(ms))
            };
            Storyboard.SetTarget(anim, Ink);
            Storyboard.SetTargetProperty(anim, "Opacity");

            var sb = new Storyboard();
            sb.Children.Add(anim);
            sb.Completed += (s, e) =>
            {
                sb.Stop();
                Ink.Opacity = to;   // deja el valor final fijo
                tcs.TrySetResult(true);
            };
            sb.Begin();
            return tcs.Task;
        }

        private void CenterView()
        {
            EventHandler<object> handler = null;
            handler = (s, e) =>
            {
                if (Scroller.ViewportWidth <= 0 || Scroller.ExtentWidth <= 0) return;
                Scroller.LayoutUpdated -= handler;

                double cx = 4000, cy = 4000;   // centro del lienzo vacío
                var strokes = Ink.InkPresenter.StrokeContainer.GetStrokes();
                if (strokes.Count > 0)
                {
                    double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
                    foreach (var st in strokes)
                    {
                        var b = st.BoundingRect;
                        x0 = Math.Min(x0, b.X); y0 = Math.Min(y0, b.Y);
                        x1 = Math.Max(x1, b.X + b.Width); y1 = Math.Max(y1, b.Y + b.Height);
                    }
                    cx = (x0 + x1) / 2; cy = (y0 + y1) / 2;
                }
                Scroller.ChangeView(cx - Scroller.ViewportWidth / 2, cy - Scroller.ViewportHeight / 2, 1f, true);
            };
            Scroller.LayoutUpdated += handler;
        }

        // ───────────── Herramientas ─────────────
        private void Tool_Click(object sender, RoutedEventArgs e)
        {
            var el = (FrameworkElement)sender;
            var clicked = (Tool)Enum.Parse(typeof(Tool), (string)el.Tag);
            bool penWasActive = tool == Tool.Pen;

            tool = clicked;
            ApplyTool();

            // Solo si el lápiz ya estaba seleccionado se abre el grosor
            if (clicked == Tool.Pen && penWasActive)
                FlyoutBase.ShowAttachedFlyout(el);
        }

        // La tinta se dibuja por encima de la interfaz: se desactiva mientras el flyout está abierto
        private void SizeFlyout_Opened(object sender, object e)
        {
            Ink.InkPresenter.IsInputEnabled = false;
        }

        private void SizeFlyout_Closed(object sender, object e)
        {
            if (!dialogOpen) Ink.InkPresenter.IsInputEnabled = tool != Tool.Pan;
        }

        private void ApplyTool()
        {
            if (!ready) return;
            TbPen.IsChecked = tool == Tool.Pen;
            TbMarker.IsChecked = tool == Tool.Highlighter;
            TbEraser.IsChecked = tool == Tool.Eraser;
            TbPan.IsChecked = tool == Tool.Pan;
            PenChevron.Visibility = tool == Tool.Pen ? Visibility.Visible : Visibility.Collapsed;

            var p = Ink.InkPresenter;
            p.IsInputEnabled = !(tool == Tool.Pan);
            p.InputProcessingConfiguration.Mode =
                tool == Tool.Eraser
                    ? Microsoft.UI.Xaml.Controls.InkInputProcessingMode.Erasing
                    : Microsoft.UI.Xaml.Controls.InkInputProcessingMode.Inking;

            UpdateAttrs();
            UpdatePreview();
        }

        private void UpdateAttrs()
        {
            if (!ready) return;
            UpdateSizePreview();
            var presenter = Ink.InkPresenter;
            var a = presenter.CopyDefaultDrawingAttributes();
            a.FitToCurve = true;   // suaviza el trazo al levantar el lápiz
            if (tool == Tool.Highlighter)
            {
                a.Color = markerColor;
                a.DrawAsHighlighter = true;
                a.IgnorePressure = true;
                a.PenTip = Windows.UI.Input.Inking.PenTipShape.Rectangle;   // punta de cincel
                a.Size = new Size(size * 1.5, size * 6);                    // angosta y alta → raya vertical
            }
            else
            {
                a.Color = penColor;
                a.DrawAsHighlighter = false;
                a.IgnorePressure = false;   // el grosor responde a la presión del Wacom
                a.Size = new Size(size, size);
            }
            presenter.UpdateDefaultDrawingAttributes(a);
        }

        private void SizeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            size = e.NewValue;
            UpdateAttrs();
        }

        private void BeginRightPan()
        {
            if (rightPanning) return;
            GetCursorPos(out rpStart);
            rpH = Scroller.HorizontalOffset;
            rpV = Scroller.VerticalOffset;
            rightPanning = true;
            panTimer.Start();
        }

        private void EndRightPan()
        {
            if (!rightPanning) return;
            rightPanning = false;
            panTimer.Stop();
        }

        private void MoveRightPan()
        {
            if (!rightPanning) return;
            POINT p;
            GetCursorPos(out p);
            double s = Root.XamlRoot.RasterizationScale;
            Scroller.ChangeView(rpH - (p.X - rpStart.X) / s, rpV - (p.Y - rpStart.Y) / s, null, true);
        }

        // ───────────── Colores y fondo ─────────────
        private static Windows.UI.Color Hex(string hex)
        {
            hex = hex.TrimStart('#');
            return Windows.UI.Color.FromArgb(255,
                Convert.ToByte(hex.Substring(0, 2), 16),
                Convert.ToByte(hex.Substring(2, 2), 16),
                Convert.ToByte(hex.Substring(4, 2), 16));
        }

        private static double Luma(Windows.UI.Color c)
        {
            return (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
        }

        private Border MakeSwatch(string hex, Action<Windows.UI.Color> onPick)
        {
            var c = Hex(hex);
            var b = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(13),
                Background = new SolidColorBrush(c),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 138, 138, 138)),
                BorderThickness = new Thickness(1)
            };
            ToolTipService.SetToolTip(b, hex);
            b.Tapped += (s, e) => onPick(c);
            return b;
        }

        private void PickPenColor(Windows.UI.Color c)
        {
            if (tool == Tool.Highlighter) markerColor = c;
            else { penColor = c; if (tool != Tool.Pen) tool = Tool.Pen; }
            ApplyTool();
        }

        private void UpdatePreview()
        {
            ColorPreview.Background = new SolidColorBrush(tool == Tool.Highlighter ? markerColor : penColor);
        }

        private void PickBgColor(Windows.UI.Color c)
        {
            bgColor = c;
            AfterBackgroundChanged();
        }

        private void PatternBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (PatternBox.SelectedIndex < 0) return;
            pattern = (Pattern)PatternBox.SelectedIndex;
            if (ready) AfterBackgroundChanged();
        }

        private void AfterBackgroundChanged()
        {
            // Contraste automático: lápiz negro ↔ blanco según el fondo
            bool dark = Luma(bgColor) < 0.4;
            if (dark && penColor.R == 0 && penColor.G == 0 && penColor.B == 0) penColor = Hex("#FFFFFF");
            else if (!dark && penColor.R == 255 && penColor.G == 255 && penColor.B == 255) penColor = Hex("#000000");

            StartBgFade();
            ApplyTool();
            SaveSettings();
        }

        private void Scroller_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
        {
            BgCanvas.Invalidate();
        }

        private void BgCanvas_Draw(CanvasControl sender, CanvasDrawEventArgs args)
        {
            DrawPattern(args.DrawingSession, pattern, shownBg,
                Scroller.HorizontalOffset, Scroller.VerticalOffset, Scroller.ZoomFactor,
                sender.ActualWidth, sender.ActualHeight);
        }

        /// <summary>
        /// Dibuja el fondo. (ox, oy) = posición del origen del lienzo en pantalla (offset de scroll / export), scale = zoom.
        /// Se usa tanto en pantalla como al exportar el PNG.
        /// </summary>
        private static void DrawPattern(CanvasDrawingSession ds, Pattern p, Windows.UI.Color bg,
            double ox, double oy, double scale, double w, double h)
        {
            ds.Clear(bg);
            if (p == Pattern.Blank) return;

            bool dark = Luma(bg) < 0.4;
            var line = dark ? Windows.UI.Color.FromArgb(60, 255, 255, 255) : Windows.UI.Color.FromArgb(85, 60, 70, 90);
            var dot = dark ? Windows.UI.Color.FromArgb(150, 255, 255, 255) : Windows.UI.Color.FromArgb(170, 60, 70, 90);

            double stepPx = Step * scale;
            if (stepPx < 5) return;   // demasiado denso al alejar mucho el zoom

            double x0 = -(((ox % stepPx) + stepPx) % stepPx);
            double y0 = -(((oy % stepPx) + stepPx) % stepPx);

            if (p == Pattern.Squares || p == Pattern.Lines)
            {
                for (double y = y0; y <= h; y += stepPx)
                    ds.DrawLine(0, (float)y, (float)w, (float)y, line, 1f);
            }
            if (p == Pattern.Squares)
            {
                for (double x = x0; x <= w; x += stepPx)
                    ds.DrawLine((float)x, 0, (float)x, (float)h, line, 1f);
            }
            if (p == Pattern.Dots)
            {
                float r = (float)Math.Max(1.2, 1.7 * scale);
                for (double y = y0; y <= h; y += stepPx)
                    for (double x = x0; x <= w; x += stepPx)
                        ds.FillCircle((float)x, (float)y, r, dot);
            }
        }

        // ───────────── Historial ─────────────
        private void DeleteStrokes(IEnumerable<InkStroke> list)
        {
            var c = Ink.InkPresenter.StrokeContainer;
            foreach (var s in list) s.Selected = true;
            c.DeleteSelected();
        }

        private List<InkStroke> AddClones(IEnumerable<InkStroke> list)
        {
            var c = Ink.InkPresenter.StrokeContainer;
            var res = new List<InkStroke>();
            foreach (var s in list)
            {
                var k = s.Clone();
                c.AddStroke(k);
                res.Add(k);
            }
            return res;
        }

        private void Undo()
        {
            if (undo.Count == 0) return;
            var en = undo.Pop();
            DeleteStrokes(en.Added);
            en.Removed = AddClones(en.Removed);
            redo.Push(en);
            dirty = true;
        }

        private void Redo()
        {
            if (redo.Count == 0) return;
            var en = redo.Pop();
            DeleteStrokes(en.Removed);
            en.Added = AddClones(en.Added);
            undo.Push(en);
            dirty = true;
        }

        private void Undo_Click(object sender, RoutedEventArgs e) { Undo(); }
        private void Redo_Click(object sender, RoutedEventArgs e) { Redo(); }
        private void Accel_Undo(KeyboardAccelerator s, KeyboardAcceleratorInvokedEventArgs a) { Undo(); a.Handled = true; }
        private void Accel_Redo(KeyboardAccelerator s, KeyboardAcceleratorInvokedEventArgs a) { Redo(); a.Handled = true; }
        private async void Accel_Copy(KeyboardAccelerator s, KeyboardAcceleratorInvokedEventArgs a) { a.Handled = true; await CopyPngAsync(); }

        private async void Clear_Click(object sender, RoutedEventArgs e)
        {
            var all = new List<InkStroke>(Ink.InkPresenter.StrokeContainer.GetStrokes());
            if (all.Count == 0) return;

            var dlg = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = "Limpiar lienzo",
                Content = "¿Borrar todo? Se puede deshacer con Ctrl+Z.",
                PrimaryButtonText = "Borrar",
                CloseButtonText = "Cancelar",
                DefaultButton = ContentDialogButton.Close
            };
            if (await ShowDialogAsync(dlg) != ContentDialogResult.Primary) return;

            undo.Push(new Entry { Removed = all });
            redo.Clear();
            DeleteStrokes(all);
            dirty = true;
        }

        // ───────────── PNG al portapapeles ─────────────
        private async void CopyPng_Click(object sender, RoutedEventArgs e) { await CopyPngAsync(); }

        private async Task CopyPngAsync()
        {
            try
            {
                var stream = await RenderPngAsync();
                if (stream == null) { Status.Text = "El lienzo está vacío."; return; }

                var dp = new DataPackage();
                dp.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));
                Clipboard.SetContent(dp);
                try { Clipboard.Flush(); } catch { }
                Status.Text = "Copiado al portapapeles como PNG.";
            }
            catch (Exception ex)
            {
                Status.Text = "No se pudo copiar: " + ex.Message;
            }
        }

        private async Task<InMemoryRandomAccessStream> RenderPngAsync()
        {
            var strokes = Ink.InkPresenter.StrokeContainer.GetStrokes();
            if (strokes.Count == 0) return null;

            double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
            foreach (var s in strokes)
            {
                var b = s.BoundingRect;
                x0 = Math.Min(x0, b.X); y0 = Math.Min(y0, b.Y);
                x1 = Math.Max(x1, b.X + b.Width); y1 = Math.Max(y1, b.Y + b.Height);
            }
            const double pad = 40;
            x0 -= pad; y0 -= pad; x1 += pad; y1 += pad;
            double bw = x1 - x0, bh = y1 - y0;

            double scale = Math.Min(2.0, 8000.0 / Math.Max(bw, bh));
            float pw = (float)Math.Ceiling(bw * scale), ph = (float)Math.Ceiling(bh * scale);

            var device = CanvasDevice.GetSharedDevice();
            using (var target = new CanvasRenderTarget(device, pw, ph, 96))
            {
                using (var ds = target.CreateDrawingSession())
                {
                    DrawPattern(ds, pattern, bgColor, x0 * scale, y0 * scale, scale, pw, ph);
                    ds.Transform = Matrix3x2.CreateTranslation((float)-x0, (float)-y0) * Matrix3x2.CreateScale((float)scale);
                    DrawStrokes(ds, strokes);
                }
                var ms = new InMemoryRandomAccessStream();
                await target.SaveAsync(ms, CanvasBitmapFileFormat.Png);
                ms.Seek(0);
                return ms;
            }
        }

        /// <summary>Pinta los trazos a partir de sus puntos (ancho según presión).</summary>
        private static void DrawStrokes(CanvasDrawingSession ds, IReadOnlyList<InkStroke> strokes)
        {
            var round = new CanvasStrokeStyle { StartCap = CanvasCapStyle.Round, EndCap = CanvasCapStyle.Round, LineJoin = CanvasLineJoin.Round };

            foreach (var s in strokes)
            {
                var at = s.DrawingAttributes;
                bool hl = at.DrawAsHighlighter;
                var c = at.Color;
                float baseW = (float)at.Size.Width;
                var pts = s.GetInkPoints();
                if (pts.Count == 0) continue;

                if (hl)
                {
                    // Barra vertical que se arrastra por el trazo; la capa aplica la transparencia
                    // una sola vez, así los solapes no se oscurecen.
                    float w = (float)at.Size.Width, h = (float)at.Size.Height;
                    var solid = Windows.UI.Color.FromArgb(255, c.R, c.G, c.B);
                    using (ds.CreateLayer(0.45f))
                    {
                        for (int i = 0; i < pts.Count; i++)
                        {
                            var a = pts[i].Position;
                            var b = pts[Math.Min(i + 1, pts.Count - 1)].Position;
                            var corners = new List<Vector2>(8);
                            foreach (var q in new[] { a, b })
                            {
                                float x = (float)q.X, y = (float)q.Y;
                                corners.Add(new Vector2(x - w / 2, y - h / 2));
                                corners.Add(new Vector2(x + w / 2, y - h / 2));
                                corners.Add(new Vector2(x + w / 2, y + h / 2));
                                corners.Add(new Vector2(x - w / 2, y + h / 2));
                            }
                            using (var geo = CanvasGeometry.CreatePolygon(ds, ConvexHull(corners).ToArray()))
                                ds.FillGeometry(geo, solid);
                        }
                    }
                    continue;
                }

                if (pts.Count == 1)
                {
                    var p0 = pts[0].Position;
                    ds.FillCircle((float)p0.X, (float)p0.Y, baseW / 2, c);
                    continue;
                }

                for (int i = 1; i < pts.Count; i++)
                {
                    float pr = (pts[i - 1].Pressure + pts[i].Pressure) / 2f;
                    float w = at.IgnorePressure ? baseW : baseW * (0.4f + 1.2f * pr);
                    ds.DrawLine(
                        (float)pts[i - 1].Position.X, (float)pts[i - 1].Position.Y,
                        (float)pts[i].Position.X, (float)pts[i].Position.Y,
                        c, w, round);
                }
            }
        }

        private static float Cross(Vector2 o, Vector2 a, Vector2 b)
        {
            return (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        }

        private static List<Vector2> ConvexHull(List<Vector2> pts)
        {
            pts.Sort((p, q) => p.X != q.X ? p.X.CompareTo(q.X) : p.Y.CompareTo(q.Y));
            var hull = new List<Vector2>();
            for (int pass = 0; pass < 2; pass++)
            {
                int start = hull.Count;
                foreach (var p in pts)
                {
                    while (hull.Count >= start + 2 && Cross(hull[hull.Count - 2], hull[hull.Count - 1], p) <= 0)
                        hull.RemoveAt(hull.Count - 1);
                    hull.Add(p);
                }
                hull.RemoveAt(hull.Count - 1);
                pts.Reverse();
            }
            return hull;
        }

        // ───────────── Mover (arrastrar el lienzo) ─────────────
        private void Scroller_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            bool penButton = false;
            if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Pen)
            {
                var pr = e.GetCurrentPoint(Scroller).Properties;
                penButton = pr.IsBarrelButtonPressed || pr.IsRightButtonPressed || pr.IsMiddleButtonPressed;
            }

            if (tool != Tool.Pan && !penButton) return;

            panning = true;
            panStart = e.GetCurrentPoint(Scroller).Position;
            panH = Scroller.HorizontalOffset;
            panV = Scroller.VerticalOffset;
            Scroller.CapturePointer(e.Pointer);
        }

        private void Scroller_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!panning) return;
            var p = e.GetCurrentPoint(Scroller).Position;
            Scroller.ChangeView(panH - (p.X - panStart.X), panV - (p.Y - panStart.Y), null, true);
        }

        private void Scroller_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (!panning) return;
            panning = false;
            Scroller.ReleasePointerCaptures();
        }

        // ───────────── Persistencia ─────────────
        private void LoadSettings()
        {
            try
            {
                if (!File.Exists(SettingsFile)) return;
                var lines = File.ReadAllLines(SettingsFile);
                Pattern p;
                if (lines.Length > 0 && Enum.TryParse(lines[0], out p)) pattern = p;
                if (lines.Length > 1) bgColor = Hex(lines[1]);
            }
            catch { }
        }

        private void SaveSettings()
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                File.WriteAllLines(SettingsFile, new[]
                {
                    pattern.ToString(),
                    string.Format("#{0:X2}{1:X2}{2:X2}", bgColor.R, bgColor.G, bgColor.B)
                });
            }
            catch { }
        }

        private async Task LoadBoardAsync()
        {
            try
            {
                if (!File.Exists(BoardFile)) return;
                using (var fs = File.OpenRead(BoardFile))
                    await Ink.InkPresenter.StrokeContainer.LoadAsync(fs.AsInputStream());
            }
            catch { /* archivo dañado: empezamos en blanco */ }
        }

        private async Task SaveBoardAsync()
        {
            saving = true;
            try
            {
                Directory.CreateDirectory(DataDir);
                string tmp = BoardFile + ".tmp";
                using (var fs = new FileStream(tmp, FileMode.Create))
                {
                    var os = fs.AsOutputStream();
                    await Ink.InkPresenter.StrokeContainer.SaveAsync(os);
                    await os.FlushAsync();
                }
                File.Move(tmp, BoardFile, true);
                dirty = false;
            }
            catch { }
            finally { saving = false; }
        }
    }
}