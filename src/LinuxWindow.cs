using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Topimetro
{
    /// <summary>Janela do Linux: GTK 3, Cairo e Pango chamados direto, já presentes na maioria dos ambientes gráficos.</summary>
    internal static unsafe class LinuxWindow
    {
        private static readonly Scene _scene = new Scene();
        private static readonly ConcurrentQueue<Action> _posted = new ConcurrentQueue<Action>();
        private static Palette _theme;
        private static IntPtr _window, _scroll, _area, _run, _copy;
        private static CancellationTokenSource _cts;
        private static bool _closing;

        /// <summary>Devolve false se não houver ambiente gráfico ou GTK 3.</summary>
        public static bool TryRun()
        {
            try { if (gtk_init_check(IntPtr.Zero, IntPtr.Zero) == 0) return false; }
            catch (DllNotFoundException) { return false; }

            _window = gtk_window_new(0);
            gtk_window_set_title(_window, "Topímetro");
            gtk_window_set_position(_window, 1);
            _theme = Palette.For(ThemeIsDark(_window));

            IntPtr box = gtk_box_new(1, 0), bar = gtk_box_new(0, 10);
            gtk_container_set_border_width(bar, 14);
            _run = gtk_button_new_with_label(L.T("Medir", "Measure"));
            _copy = gtk_button_new_with_label(L.T("Copiar resultado", "Copy result"));
            gtk_style_context_add_class(gtk_widget_get_style_context(_run), "suggested-action");
            gtk_widget_set_size_request(_run, 100, -1);
            gtk_widget_set_sensitive(_run, 0);
            gtk_widget_set_no_show_all(_copy, 1);
            gtk_box_pack_start(bar, _run, 0, 0, 0);
            gtk_box_pack_start(bar, _copy, 0, 0, 0);

            _scroll = gtk_scrolled_window_new(IntPtr.Zero, IntPtr.Zero);
            gtk_scrolled_window_set_policy(_scroll, 2, 1);          // sem barra horizontal, vertical automática
            _area = gtk_drawing_area_new();
            gtk_container_add(_scroll, _area);
            gtk_box_pack_start(box, bar, 0, 0, 0);
            gtk_box_pack_start(box, _scroll, 1, 1, 0);
            gtk_container_add(_window, box);

            Connect(_area, "draw", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int>)&OnDraw);
            Connect(_run, "clicked", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&OnRun);
            Connect(_copy, "clicked", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&OnCopy);
            Connect(_window, "delete-event", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int>)&OnClose);

            gtk_window_set_default_size(_window, 680, 560);
            Refit();
            gtk_widget_show_all(_window);

            Task.Run(() =>
            {
                var found = Runner.Devices(out string error);
                Post(() =>
                {
                    _scene.Devices = found;
                    if (error != null) _scene.Note = L.T("Não foi possível listar as GPUs: ", "Could not list the GPUs: ") + error;
                    gtk_widget_set_sensitive(_run, 1);
                    Refit();
                    // Altura que mostra tudo sem rolagem; o gerenciador de janelas limita à tela.
                    gtk_window_resize(_window, 680, Math.Min(_scene.FullHeight(680) + 64, 1000));
                });
            });
            gtk_main();
            return true;
        }

        private static bool ThemeIsDark(IntPtr widget)
        {
            double* c = stackalloc double[4];
            if (gtk_style_context_lookup_color(gtk_widget_get_style_context(widget), "theme_bg_color", c) == 0) return false;
            return 0.299 * c[0] + 0.587 * c[1] + 0.114 * c[2] < 0.5;
        }

        private static void Refit()
        {
            gtk_widget_set_size_request(_area, -1, _scene.Render(null, Math.Max(400, gtk_widget_get_allocated_width(_area))));
            gtk_widget_queue_draw(_area);
        }

        /// <summary>Executa na thread da janela.</summary>
        private static void Post(Action a)
        {
            _posted.Enqueue(a);
            g_idle_add((IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, int>)&OnIdle, IntPtr.Zero);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int OnIdle(IntPtr data)
        {
            if (_posted.TryDequeue(out var a)) a();
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void OnRun(IntPtr button, IntPtr data)
        {
            if (_cts != null) { _cts.Cancel(); gtk_widget_set_sensitive(_run, 0); return; }
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            var devices = _scene.Devices;
            gtk_button_set_label(_run, L.T("Cancelar", "Cancel"));
            gtk_widget_hide(_copy);
            foreach (var d in devices) { d.Done = false; d.Error = null; }
            Refit();
            Task.Run(() =>
            {
                try
                {
                    foreach (var d in devices)
                    {
                        Progress(d, L.T("preparando", "preparing"), double.NaN);
                        Runner.Run(d, (stage, v) => Progress(d, stage, v), ct);
                    }
                }
                catch (OperationCanceledException) { }
                Progress(null, null, double.NaN);
                Post(Finished);
            });
        }

        private static void Progress(DeviceResult d, string stage, double live) => Post(() =>
        {
            _scene.Active = d; _scene.Stage = stage; _scene.Live = live;
            Refit();
        });

        private static void Finished()
        {
            _cts.Dispose();
            _cts = null;
            if (_closing) { gtk_main_quit(); return; }
            gtk_button_set_label(_run, L.T("Medir", "Measure"));
            gtk_widget_set_sensitive(_run, 1);
            if (_scene.Devices.Any(d => d.Done)) gtk_widget_show(_copy);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void OnCopy(IntPtr button, IntPtr data)
        {
            IntPtr clip = gtk_clipboard_get(gdk_atom_intern("CLIPBOARD", 0));
            gtk_clipboard_set_text(clip, Runner.Report(_scene.Devices), -1);
            gtk_clipboard_store(clip);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int OnClose(IntPtr window, IntPtr ev, IntPtr data)
        {
            // Espera a medição parar para liberar a GPU em ordem.
            if (_cts == null) { gtk_main_quit(); return 0; }
            _closing = true;
            _cts.Cancel();
            gtk_widget_set_sensitive(_window, 0);
            return 1;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int OnDraw(IntPtr widget, IntPtr cairo, IntPtr data)
        {
            var p = new Painter(cairo);
            p.Color(_theme.Page);
            cairo_paint(cairo);
            _scene.Render(p, gtk_widget_get_allocated_width(widget));
            return 1;
        }

        private static void Connect(IntPtr obj, string signal, IntPtr fn) => g_signal_connect_data(obj, signal, fn, IntPtr.Zero, IntPtr.Zero, 0);

        private sealed class Painter : IPainter
        {
            private const int Pango = 1024;
            private readonly IntPtr _c;
            public Painter(IntPtr cairo) { _c = cairo; }

            public void Color(int c) => cairo_set_source_rgb(_c, (c >> 16 & 255) / 255.0, (c >> 8 & 255) / 255.0, (c & 255) / 255.0);

            public void Text(string s, Face face, Ink ink, int x, int y, int w, int h, bool right, bool middle, bool wrap)
            {
                IntPtr l = pango_cairo_create_layout(_c);
                IntPtr f = pango_font_description_from_string(face == Face.Small ? "Sans" : "Sans Bold");
                int px = face == Face.Small ? 12 : face == Face.Bold ? 13 : face == Face.Title ? 15 : 28;
                pango_font_description_set_absolute_size(f, px * Pango);
                pango_layout_set_font_description(l, f);
                pango_layout_set_text(l, s, -1);
                pango_layout_set_width(l, w * Pango);
                if (wrap) pango_layout_set_height(l, h * Pango);
                pango_layout_set_ellipsize(l, 3);
                pango_layout_set_alignment(l, right ? 2 : 0);
                int tw, th;
                pango_layout_get_pixel_size(l, &tw, &th);
                Color(_theme[ink]);
                cairo_move_to(_c, x, middle ? y + (h - th) / 2 : y);
                pango_cairo_show_layout(_c, l);
                pango_font_description_free(f);
                g_object_unref(l);
            }

            public void Card(int x, int y, int w, int h, int radius, bool active)
            {
                double l = x + 0.5, t = y + 0.5, r = x + w - 0.5, b = y + h - 0.5;
                cairo_new_path(_c);
                cairo_arc(_c, r - radius, t + radius, radius, -Math.PI / 2, 0);
                cairo_arc(_c, r - radius, b - radius, radius, 0, Math.PI / 2);
                cairo_arc(_c, l + radius, b - radius, radius, Math.PI / 2, Math.PI);
                cairo_arc(_c, l + radius, t + radius, radius, Math.PI, 3 * Math.PI / 2);
                cairo_close_path(_c);
                Color(_theme.Surface);
                cairo_fill_preserve(_c);
                Color(active ? _theme.Accent : _theme.Line);
                cairo_set_line_width(_c, active ? 2 : 1);
                cairo_stroke(_c);
            }

            public void Bar(int x, int y, int w, int h, int radius, Ink ink)
            {
                double r = Math.Min(radius, w / 2.0);
                cairo_new_path(_c);
                cairo_move_to(_c, x, y);
                cairo_arc(_c, x + w - r, y + r, r, -Math.PI / 2, 0);
                cairo_arc(_c, x + w - r, y + h - r, r, 0, Math.PI / 2);
                cairo_line_to(_c, x, y + h);
                cairo_close_path(_c);
                Color(_theme[ink]);
                cairo_fill(_c);
            }

            public void VerticalLine(int x, int y1, int y2)
            {
                cairo_new_path(_c);
                cairo_move_to(_c, x + 0.5, y1);
                cairo_line_to(_c, x + 0.5, y2);
                Color(_theme.Line);
                cairo_set_line_width(_c, 1);
                cairo_stroke(_c);
            }
        }

        #region Declarações

        private const string Gtk = "libgtk-3.so.0", Gdk = "libgdk-3.so.0", GObject = "libgobject-2.0.so.0", GLib = "libglib-2.0.so.0";
        private const string Cairo = "libcairo.so.2", PangoLib = "libpango-1.0.so.0", PangoCairo = "libpangocairo-1.0.so.0";
        private const UnmanagedType U8 = UnmanagedType.LPUTF8Str;

        [DllImport(Gtk)] private static extern int gtk_init_check(IntPtr argc, IntPtr argv);
        [DllImport(Gtk)] private static extern void gtk_main();
        [DllImport(Gtk)] private static extern void gtk_main_quit();
        [DllImport(Gtk)] private static extern IntPtr gtk_window_new(int type);
        [DllImport(Gtk)] private static extern void gtk_window_set_title(IntPtr w, [MarshalAs(U8)] string s);
        [DllImport(Gtk)] private static extern void gtk_window_set_position(IntPtr w, int p);
        [DllImport(Gtk)] private static extern void gtk_window_set_default_size(IntPtr w, int x, int y);
        [DllImport(Gtk)] private static extern void gtk_window_resize(IntPtr w, int x, int y);
        [DllImport(Gtk)] private static extern IntPtr gtk_box_new(int orientation, int spacing);
        [DllImport(Gtk)] private static extern void gtk_box_pack_start(IntPtr b, IntPtr c, int expand, int fill, uint pad);
        [DllImport(Gtk)] private static extern void gtk_container_add(IntPtr c, IntPtr w);
        [DllImport(Gtk)] private static extern void gtk_container_set_border_width(IntPtr c, uint w);
        [DllImport(Gtk)] private static extern IntPtr gtk_button_new_with_label([MarshalAs(U8)] string s);
        [DllImport(Gtk)] private static extern void gtk_button_set_label(IntPtr b, [MarshalAs(U8)] string s);
        [DllImport(Gtk)] private static extern IntPtr gtk_scrolled_window_new(IntPtr h, IntPtr v);
        [DllImport(Gtk)] private static extern void gtk_scrolled_window_set_policy(IntPtr s, int h, int v);
        [DllImport(Gtk)] private static extern IntPtr gtk_drawing_area_new();
        [DllImport(Gtk)] private static extern void gtk_widget_show_all(IntPtr w);
        [DllImport(Gtk)] private static extern void gtk_widget_show(IntPtr w);
        [DllImport(Gtk)] private static extern void gtk_widget_hide(IntPtr w);
        [DllImport(Gtk)] private static extern void gtk_widget_set_no_show_all(IntPtr w, int v);
        [DllImport(Gtk)] private static extern void gtk_widget_set_sensitive(IntPtr w, int v);
        [DllImport(Gtk)] private static extern void gtk_widget_set_size_request(IntPtr w, int x, int y);
        [DllImport(Gtk)] private static extern void gtk_widget_queue_draw(IntPtr w);
        [DllImport(Gtk)] private static extern int gtk_widget_get_allocated_width(IntPtr w);
        [DllImport(Gtk)] private static extern IntPtr gtk_widget_get_style_context(IntPtr w);
        [DllImport(Gtk)] private static extern void gtk_style_context_add_class(IntPtr c, [MarshalAs(U8)] string s);
        [DllImport(Gtk)] private static extern int gtk_style_context_lookup_color(IntPtr c, [MarshalAs(U8)] string s, double* rgba);
        [DllImport(Gtk)] private static extern IntPtr gtk_clipboard_get(IntPtr atom);
        [DllImport(Gtk)] private static extern void gtk_clipboard_set_text(IntPtr c, [MarshalAs(U8)] string s, int len);
        [DllImport(Gtk)] private static extern void gtk_clipboard_store(IntPtr c);
        [DllImport(Gdk)] private static extern IntPtr gdk_atom_intern([MarshalAs(U8)] string s, int onlyIfExists);
        [DllImport(GObject)] private static extern ulong g_signal_connect_data(IntPtr o, [MarshalAs(U8)] string signal, IntPtr fn, IntPtr data, IntPtr destroy, int flags);
        [DllImport(GObject)] private static extern void g_object_unref(IntPtr o);
        [DllImport(GLib)] private static extern uint g_idle_add(IntPtr fn, IntPtr data);
        [DllImport(Cairo)] private static extern void cairo_paint(IntPtr c);
        [DllImport(Cairo)] private static extern void cairo_set_source_rgb(IntPtr c, double r, double g, double b);
        [DllImport(Cairo)] private static extern void cairo_new_path(IntPtr c);
        [DllImport(Cairo)] private static extern void cairo_close_path(IntPtr c);
        [DllImport(Cairo)] private static extern void cairo_move_to(IntPtr c, double x, double y);
        [DllImport(Cairo)] private static extern void cairo_line_to(IntPtr c, double x, double y);
        [DllImport(Cairo)] private static extern void cairo_arc(IntPtr c, double x, double y, double r, double a, double b);
        [DllImport(Cairo)] private static extern void cairo_fill(IntPtr c);
        [DllImport(Cairo)] private static extern void cairo_fill_preserve(IntPtr c);
        [DllImport(Cairo)] private static extern void cairo_stroke(IntPtr c);
        [DllImport(Cairo)] private static extern void cairo_set_line_width(IntPtr c, double w);
        [DllImport(PangoCairo)] private static extern IntPtr pango_cairo_create_layout(IntPtr c);
        [DllImport(PangoCairo)] private static extern void pango_cairo_show_layout(IntPtr c, IntPtr l);
        [DllImport(PangoLib)] private static extern IntPtr pango_font_description_from_string([MarshalAs(U8)] string s);
        [DllImport(PangoLib)] private static extern void pango_font_description_set_absolute_size(IntPtr f, double s);
        [DllImport(PangoLib)] private static extern void pango_font_description_free(IntPtr f);
        [DllImport(PangoLib)] private static extern void pango_layout_set_font_description(IntPtr l, IntPtr f);
        [DllImport(PangoLib)] private static extern void pango_layout_set_text(IntPtr l, [MarshalAs(U8)] string s, int len);
        [DllImport(PangoLib)] private static extern void pango_layout_set_width(IntPtr l, int w);
        [DllImport(PangoLib)] private static extern void pango_layout_set_height(IntPtr l, int h);
        [DllImport(PangoLib)] private static extern void pango_layout_set_ellipsize(IntPtr l, int m);
        [DllImport(PangoLib)] private static extern void pango_layout_set_alignment(IntPtr l, int a);
        [DllImport(PangoLib)] private static extern void pango_layout_get_pixel_size(IntPtr l, int* w, int* h);

        #endregion
    }
}
