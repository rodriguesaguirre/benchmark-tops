using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Topimetro
{
    internal sealed class MainForm : Form
    {
        private readonly Palette _theme = Palette.For(WindowsIsDark());
        private readonly Button _run, _copy;
        private readonly Canvas _canvas;
        private List<DeviceResult> _devices = new List<DeviceResult>();
        private CancellationTokenSource _cts;
        private bool _closing;

        public MainForm()
        {
            float s = DeviceDpi / 96f;
            int Px(int v) => (int)Math.Round(v * s);

            Text = "Topímetro";
            Font = new Font("Segoe UI", 9f);
            BackColor = Canvas.Rgb(_theme.Page);
            ForeColor = Canvas.Rgb(_theme.Primary);
            ClientSize = new Size(Px(680), Px(690));
            MinimumSize = new Size(Px(540), Px(420));
            StartPosition = FormStartPosition.CenterScreen;

            var top = new Panel { Dock = DockStyle.Top, Height = Px(56), BackColor = Canvas.Rgb(_theme.Page) };
            _run = MakeButton(L.T("Medir", "Measure"), Px(16), Px(100), true);
            _copy = MakeButton(L.T("Copiar resultado", "Copy result"), Px(126), Px(140), false);
            _copy.Visible = false;
            _run.Click += OnRun;
            _copy.Click += (o, e) =>
            {
                try { Clipboard.SetText(Runner.Report(_devices)); }
                catch (ExternalException) { MessageBox.Show(this, L.T("A área de transferência está em uso por outro programa. Tente de novo.", "The clipboard is in use by another program. Try again."), Text); }
            };
            top.Controls.AddRange(new Control[] { _run, _copy });

            _canvas = new Canvas(_theme) { Dock = DockStyle.Fill };
            Controls.Add(_canvas);
            Controls.Add(top);
            AcceptButton = _run;

            Button MakeButton(string text, int x, int w, bool primary)
            {
                var b = new Button
                {
                    Text = text, Left = x, Top = Px(14), Width = w, Height = Px(32), FlatStyle = FlatStyle.Flat,
                    BackColor = Canvas.Rgb(primary ? _theme.Accent : _theme.Surface), ForeColor = primary ? Color.White : Canvas.Rgb(_theme.Primary)
                };
                b.FlatAppearance.BorderColor = Canvas.Rgb(primary ? _theme.Accent : _theme.Line);
                return b;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int dark = _theme.Dark ? 1 : 0;
            DwmSetWindowAttribute(Handle, 20, ref dark, 4);
        }

        protected override async void OnShown(EventArgs e)
        {
            base.OnShown(e);
            _run.Enabled = false;
            string gpuError = null;
            var found = await Task.Run(() => Runner.Devices(out gpuError));
            if (IsDisposed) return;
            _devices = found;
            _canvas.Note = gpuError == null ? null : L.T("Não foi possível listar as GPUs: ", "Could not list the GPUs: ") + gpuError;
            _canvas.SetDevices(_devices);
            FitToContent();
            _run.Enabled = true;
        }

        /// <summary>Altura que mostra tudo sem rolagem, com as linhas do gráfico que ainda vão aparecer.</summary>
        private void FitToContent()
        {
            Rectangle area = Screen.FromControl(this).WorkingArea;
            int chrome = Height - _canvas.ClientSize.Height;
            Height = Math.Min(area.Height, chrome + _canvas.FullHeight);
            if (Bottom > area.Bottom) Top = Math.Max(area.Top, area.Bottom - Height);
        }

        private async void OnRun(object sender, EventArgs e)
        {
            if (_cts != null) { _cts.Cancel(); _run.Enabled = false; return; }
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _run.Text = L.T("Cancelar", "Cancel");
            _copy.Visible = false;
            foreach (var d in _devices) { d.Done = false; d.Error = null; }
            _canvas.SetDevices(_devices);
            // Impede que o computador durma no meio da medição.
            SetThreadExecutionState(0x80000001);
            try
            {
                foreach (var d in _devices)
                {
                    _canvas.SetProgress(d, L.T("preparando", "preparing"), double.NaN);
                    await Task.Run(() => Runner.Run(d, (stage, v) => Post(() => _canvas.SetProgress(d, stage, v)), ct));
                    _canvas.SetProgress(null, null, double.NaN);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                SetThreadExecutionState(0x80000000);
                _cts.Dispose();
                _cts = null;
            }
            if (_closing) { Close(); return; }
            _canvas.SetProgress(null, null, double.NaN);
            _run.Text = L.T("Medir", "Measure");
            _run.Enabled = true;
            _copy.Visible = _devices.Any(d => d.Done);
        }

        private void Post(Action a)
        {
            if (IsHandleCreated && !IsDisposed) BeginInvoke(a);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Espera a medição parar para liberar a GPU em ordem.
            if (_cts != null) { _closing = true; _cts.Cancel(); Enabled = false; e.Cancel = true; }
            base.OnFormClosing(e);
        }

        private static bool WindowsIsDark() =>
            Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is int v && v == 0;

        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
        [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint f);
    }

    /// <summary>Mostra a cena com GDI+.</summary>
    internal sealed class Canvas : Panel, IPainter
    {
        private readonly Palette _t;
        private readonly Font[] _fonts;
        private readonly Scene _scene = new Scene();
        private Graphics _g;

        public Canvas(Palette t)
        {
            _t = t;
            _scene.Scale = DeviceDpi / 96f;
            DoubleBuffered = true;
            ResizeRedraw = true;
            AutoScroll = true;
            _fonts = new[] { new Font("Segoe UI", 9f), new Font("Segoe UI Semibold", 10.5f), new Font("Segoe UI Semibold", 12f), new Font("Segoe UI Semibold", 22f) };
        }

        public string Note { set => _scene.Note = value; }
        public int FullHeight => _scene.FullHeight(ClientSize.Width);

        public void SetDevices(List<DeviceResult> d) { _scene.Devices = d; Refit(); }

        public void SetProgress(DeviceResult d, string stage, double live)
        {
            _scene.Active = d; _scene.Stage = stage; _scene.Live = live;
            Refit();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (_t.Dark) SetWindowTheme(Handle, "DarkMode_Explorer", null);
        }

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] private static extern int SetWindowTheme(IntPtr h, string app, string ids);

        private void Refit()
        {
            AutoScrollMinSize = new Size(0, _scene.Render(null, ClientSize.Width));
            AccessibleName = Runner.Report(_scene.Devices);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            _g = e.Graphics;
            _g.SmoothingMode = SmoothingMode.AntiAlias;
            _g.TranslateTransform(0, AutoScrollPosition.Y);
            _scene.Render(this, ClientSize.Width);
            _g = null;
        }

        public static Color Rgb(int c) => Color.FromArgb(255, Color.FromArgb(c));

        void IPainter.Text(string s, Face face, Ink ink, int x, int y, int w, int h, bool right, bool middle, bool wrap)
        {
            var f = TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;
            if (right) f |= TextFormatFlags.Right;
            if (middle) f |= TextFormatFlags.VerticalCenter;
            if (wrap) f |= TextFormatFlags.WordBreak;
            // TextRenderer ignora a translação do Graphics: a rolagem entra na mão.
            TextRenderer.DrawText(_g, s, _fonts[(int)face], new Rectangle(x, y + AutoScrollPosition.Y, w, h), Rgb(_t[ink]), f);
        }

        void IPainter.Card(int x, int y, int w, int h, int radius, bool active)
        {
            int d = radius * 2;
            using (var p = new GraphicsPath())
            using (var fill = new SolidBrush(Rgb(_t.Surface)))
            using (var line = new Pen(Rgb(active ? _t.Accent : _t.Line), active ? 2 : 1))
            {
                p.AddArc(x, y, d, d, 180, 90); p.AddArc(x + w - d, y, d, d, 270, 90);
                p.AddArc(x + w - d, y + h - d, d, d, 0, 90); p.AddArc(x, y + h - d, d, d, 90, 90);
                p.CloseFigure();
                _g.FillPath(fill, p); _g.DrawPath(line, p);
            }
        }

        void IPainter.Bar(int x, int y, int w, int h, int radius, Ink ink)
        {
            int d = Math.Min(radius * 2, w);
            using (var p = new GraphicsPath())
            using (var fill = new SolidBrush(Rgb(_t[ink])))
            {
                if (d < 2) p.AddRectangle(new Rectangle(x, y, w, h));
                else
                {
                    p.AddLine(x, y, x + w - d, y);
                    p.AddArc(x + w - d, y, d, d, 270, 90);
                    p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
                    p.AddLine(x + w - d, y + h, x, y + h);
                    p.CloseFigure();
                }
                _g.FillPath(fill, p);
            }
        }

        void IPainter.VerticalLine(int x, int y1, int y2)
        {
            using (var line = new Pen(Rgb(_t.Line))) _g.DrawLine(line, x, y1, x, y2);
        }
    }
}
