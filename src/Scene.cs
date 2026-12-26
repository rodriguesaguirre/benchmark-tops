using System;
using System.Collections.Generic;
using System.Linq;

namespace Topimetro
{
    internal enum Face { Small, Bold, Title, Big }
    internal enum Ink { Primary, Secondary, Error, Accent, Neutral, Line, Surface }

    /// <summary>O que cada sistema precisa saber desenhar.</summary>
    internal interface IPainter
    {
        void Text(string s, Face face, Ink ink, int x, int y, int w, int h, bool right = false, bool middle = false, bool wrap = false);
        void Card(int x, int y, int w, int h, int radius, bool active);
        /// <summary>Barra reta na base e arredondada na ponta do valor.</summary>
        void Bar(int x, int y, int w, int h, int radius, Ink ink);
        void VerticalLine(int x, int y1, int y2);
    }

    /// <summary>Conteúdo da janela, igual no Windows e no Linux: cartões dos componentes e comparação com NPUs.</summary>
    internal sealed class Scene
    {
        public List<DeviceResult> Devices = new List<DeviceResult>();
        public DeviceResult Active;
        public string Stage, Note;
        public double Live = double.NaN;
        public float Scale = 1;

        private int Px(double v) => (int)Math.Round(v * Scale);

        /// <summary>Altura com todos os componentes já medidos.</summary>
        public int FullHeight(int width) => Render(null, width) + Devices.Count(d => !d.Done) * Px(26);

        /// <summary>Desenha tudo (ou só mede, com p nulo) e devolve a altura total.</summary>
        public int Render(IPainter p, int width)
        {
            int pad = Px(16), w = width - 2 * pad, y = Px(4);
            foreach (var d in Devices) y = Card(p, d, pad, y, w) + Px(10);
            if (Note != null) { p?.Text(Note, Face.Small, Ink.Error, pad, y, w, Px(36), wrap: true); y += Px(40); }
            return Chart(p, pad, y + Px(2), w) + pad;
        }

        private int Card(IPainter p, DeviceResult d, int x, int y, int w)
        {
            int h = Px(82), numW = Px(150), textW = w - numW - Px(40);
            bool active = d == Active;
            p?.Card(x, y, w - 1, h, Px(8), active);

            int tx = x + Px(16);
            p?.Text(d.Name, Face.Bold, Ink.Primary, tx, y + Px(11), textW, Px(22));
            string l1, l2 = "";
            if (active) l1 = L.T("Medindo: ", "Measuring: ") + Stage;
            else if (d.Error != null) l1 = d.Error;
            else if (!d.Done) l1 = d.Kind + L.T(", ainda não medida", ", not measured yet");
            else
            {
                l1 = L.T("Matriz completa: ", "Full matrix: ") + Runner.Tops(d.MatrixInt8) + L.T(" em INT8", " in INT8")
                    + (double.IsNaN(d.MatrixFp16) ? "" : ", " + Runner.Tops(d.MatrixFp16) + L.T(" em FP16", " in FP16"));
                l2 = (double.IsNaN(d.PeakFp16) ? "" : L.T("Pico FP16: ", "FP16 peak: ") + Runner.Tops(d.PeakFp16) + ". ") + L.T("Medição: ", "Measured with: ") + d.Method;
            }
            p?.Text(l1, Face.Small, d.Error != null && !active ? Ink.Error : Ink.Secondary, tx, y + Px(35), textW, Px(18));
            p?.Text(l2, Face.Small, Ink.Secondary, tx, y + Px(54), textW, Px(18));

            double v = active ? Live : d.Done ? d.Equivalent : double.NaN;
            int nx = x + w - numW - Px(16);
            p?.Text(Runner.Tops(v), Face.Big, active || double.IsNaN(v) ? Ink.Secondary : Ink.Primary, nx, y + Px(9), numW, Px(42), right: true);
            p?.Text(active ? L.T("TOPS agora", "TOPS now") : L.T("TOPS equivalentes", "equivalent TOPS"), Face.Small, Ink.Secondary, nx, y + Px(54), numW, Px(18), right: true);
            return y + h;
        }

        private int Chart(IPainter p, int x, int y, int w)
        {
            p?.Text(L.T("Comparação com NPUs", "Comparison with NPUs"), Face.Title, Ink.Primary, x, y, w, Px(24));
            y += Px(26);
            p?.Text(L.T("TOPS em INT8. Azul: medido neste computador. Cinza: anunciado pelo fabricante.", "INT8 TOPS. Blue: measured on this computer. Gray: advertised by the vendor."), Face.Small, Ink.Secondary, x, y, w, Px(18));
            y += Px(28);

            var rows = NpuReference.All.Select(r => (r.Name, r.Tops, Mine: false))
                .Concat(Devices.Where(d => d.Done).Select(d => (d.Name, Tops: d.Equivalent, Mine: true)))
                .OrderByDescending(r => r.Tops).ToList();
            double max = rows.Max(r => r.Tops);
            int nameW = Math.Min(Px(230), w * 2 / 5), valW = Px(52), rowH = Px(26), barH = Px(14);
            int bx = x + nameW + Px(12), bw = Math.Max(1, w - nameW - Px(12) - valW);
            foreach (var r in rows)
            {
                p?.Text(r.Name, r.Mine ? Face.Bold : Face.Small, r.Mine ? Ink.Primary : Ink.Secondary, x, y, nameW, rowH, middle: true);
                int len = Math.Max(Px(2), (int)(bw * r.Tops / max));
                p?.Bar(bx, y + (rowH - barH) / 2, len, barH, Px(4), r.Mine ? Ink.Accent : Ink.Neutral);
                p?.Text(r.Mine ? Runner.Tops(r.Tops) : r.Tops.ToString("0"), r.Mine ? Face.Bold : Face.Small, Ink.Primary, bx + len + Px(8), y, valW, rowH, middle: true);
                y += rowH;
            }
            p?.VerticalLine(bx, y - rows.Count * rowH, y);

            y += Px(10);
            p?.Text(L.T("O TOPS equivalente é o pico aritmético, o mesmo critério dos fabricantes de NPU. Ele não considera consumo: uma NPU entrega o valor dela com poucos watts.",
                    "Equivalent TOPS is the arithmetic peak, the same criterion NPU vendors use. It does not consider power: an NPU delivers its number on a few watts."),
                Face.Small, Ink.Secondary, x, y, w, Px(38), wrap: true);
            return y + Px(38);
        }
    }

    /// <summary>Cores em 0xRRGGBB.</summary>
    internal sealed class Palette
    {
        public bool Dark;
        public int Page, Surface, Primary, Secondary, Line, Accent, Neutral, Error;

        public static Palette For(bool dark) => dark
            ? new Palette { Dark = true, Page = 0x111111, Surface = 0x191919, Primary = 0xefefef, Secondary = 0x9c9c9c, Line = 0x303030, Accent = 0x257de0, Neutral = 0x6b6b6b, Error = 0xf07a7a }
            : new Palette { Page = 0xf5f5f5, Surface = 0xffffff, Primary = 0x191919, Secondary = 0x666666, Line = 0xe0e0e0, Accent = 0x257de0, Neutral = 0xa3a3a3, Error = 0xb52a2b };

        public int this[Ink i] => i == Ink.Primary ? Primary : i == Ink.Secondary ? Secondary : i == Ink.Error ? Error
            : i == Ink.Accent ? Accent : i == Ink.Neutral ? Neutral : i == Ink.Line ? Line : Surface;
    }
}
