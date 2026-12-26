using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;

namespace Topimetro
{
    internal sealed class DeviceResult
    {
        public string Name, Kind, Method = "", Error;
        public GpuInfo Gpu;                 // null = CPU
        public bool Done;
        /// <summary>Teto aritmético medido só com registradores. NaN = a GPU não permite medir.</summary>
        public double PeakInt8 = double.NaN, PeakFp16 = double.NaN;
        /// <summary>Multiplicação de matrizes completa, com acesso à memória.</summary>
        public double MatrixInt8 = double.NaN, MatrixFp16 = double.NaN;

        /// <summary>
        /// O número comparável ao TOPS anunciado das NPUs: pico INT8, 1 MAC = 2 operações.
        /// Sem o teste de pico, vale o melhor resultado em matriz INT8.
        /// </summary>
        public double Equivalent => double.IsNaN(PeakInt8) ? MatrixInt8 : PeakInt8;
        public bool EquivalentIsPeak => !double.IsNaN(PeakInt8);
    }

    internal static class Runner
    {
        public static List<DeviceResult> Devices(out string gpuError)
        {
            var list = new List<DeviceResult> { new DeviceResult { Name = CpuName(), Kind = "CPU" } };
            gpuError = null;
            try
            {
                foreach (var g in ListGpus())
                    list.Add(new DeviceResult { Name = GpuName(g.Name), Kind = "GPU", Gpu = g });
            }
            catch (Exception e) { gpuError = e.Message; }
            return list;
        }

#if NETFRAMEWORK
        private static List<GpuInfo> ListGpus() => GpuBench.Enumerate();
#else
        /// <summary>Inclui o Vulkan por CPU (llvmpipe); só para testar o programa sem GPU.</summary>
        public static bool SoftwareGpus;

        private static List<GpuInfo> ListGpus()
        {
            try { return VulkanBench.Enumerate(SoftwareGpus); }
            catch (DllNotFoundException) { throw new NotSupportedException(L.T("o Vulkan não está instalado (libvulkan.so.1).", "Vulkan is not installed (libvulkan.so.1).")); }
        }
#endif

        /// <param name="progress">Etapa em andamento e a última amostra (NaN no início da etapa).</param>
        public static void Run(DeviceResult d, Action<string, double> progress, CancellationToken ct)
        {
            d.PeakInt8 = d.PeakFp16 = d.MatrixInt8 = d.MatrixFp16 = double.NaN;
            d.Error = null; d.Done = false; d.Method = "";
            try
            {
                if (d.Gpu == null) RunCpu(d, progress, ct); else RunGpu(d, progress, ct);
                d.Done = true;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { d.Error = e.Message; }
        }

        private static void RunCpu(DeviceResult d, Action<string, double> progress, CancellationToken ct)
        {
            var cpu = new CpuBench();
            if (cpu.Isa == CpuIsa.None) throw new NotSupportedException(L.T("Este processador não tem AVX2.", "This processor does not have AVX2."));
            if (!cpu.Verify()) throw new InvalidOperationException(L.T("A conferência do cálculo falhou.", "The calculation check failed."));
            d.Method = $"{cpu.IsaName}, {Environment.ProcessorCount} threads";
            progress(L.T("INT8, pico", "INT8, peak"), double.NaN);
            d.PeakInt8 = cpu.Run(true, 3, v => progress(L.T("INT8, pico", "INT8, peak"), v), ct);
            progress(L.T("INT8, matriz completa", "INT8, full matrix"), double.NaN);
            d.MatrixInt8 = cpu.Run(false, 3, v => progress(L.T("INT8, matriz completa", "INT8, full matrix"), v), ct);
        }

#if NETFRAMEWORK
        private static void RunGpu(DeviceResult d, Action<string, double> progress, CancellationToken ct)
        {
            using (var vk = VulkanBench.TryOpen(d.Gpu, false))
            {
                Exception last = null;
                foreach (var prec in new[] { Precision.Int8, Precision.Float16 })
                {
                    string p = prec == Precision.Int8 ? "INT8" : "FP16";
                    progress(p + L.T(", preparando", ", preparing"), double.NaN);

                    // Ensaio curto no DirectML: estima a velocidade e define o tamanho da matriz,
                    // para que uma única execução nunca chegue perto do limite de 2 s do Windows.
                    double dml = 0;
                    try { using (var g = new GpuBench(d.Gpu)) dml = g.Run(prec, 1024, 0.2, 1, 0.15, null, ct); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception e) { last = e; }
                    int n = dml < 0.5 ? 1024 : dml < 4 ? 2048 : 4096;

                    double matrix = double.NaN, peak = double.NaN;
                    if (vk != null && vk.Supports(prec))
                    {
                        try
                        {
                            peak = vk.Run(prec, true, n, 3, 0.7, v => progress(p + L.T(", pico", ", peak"), v), ct);
                            matrix = vk.Run(prec, false, n, 3, 0.7, v => progress(p + L.T(", matriz completa", ", full matrix"), v), ct);
                        }
                        catch (VulkanException e) { last = e; }
                    }
                    if (dml > 0 && !(matrix >= dml))
                        using (var g = new GpuBench(d.Gpu)) matrix = g.Run(prec, n, 0.6, 3, 0.7, v => progress(p + L.T(", matriz completa", ", full matrix"), v), ct);

                    if (prec == Precision.Int8) { d.PeakInt8 = peak; d.MatrixInt8 = matrix; }
                    else { d.PeakFp16 = peak; d.MatrixFp16 = matrix; }
                }
                if (double.IsNaN(d.Equivalent)) throw last ?? new InvalidOperationException(L.T("A GPU não executa INT8.", "The GPU does not run INT8."));
                d.Method = d.EquivalentIsPeak ? L.T("unidades matriciais via Vulkan", "matrix units via Vulkan") : "DirectML";
            }
        }

#else
        private static void RunGpu(DeviceResult d, Action<string, double> progress, CancellationToken ct)
        {
            using (var vk = VulkanBench.TryOpen(d.Gpu, true))
            {
                if (vk == null) throw new NotSupportedException(L.T("O driver não oferece INT8 no Vulkan 1.3.", "The driver does not offer INT8 in Vulkan 1.3."));
                bool dot = false;
                foreach (var prec in new[] { Precision.Int8, Precision.Float16 })
                {
                    if (!vk.Supports(prec)) continue;
                    string p = prec == Precision.Int8 ? "INT8" : "FP16";
                    progress(p + L.T(", preparando", ", preparing"), double.NaN);
                    // Ensaio curto: define o tamanho da matriz para que nenhuma execução demore demais.
                    double trial = vk.Run(prec, false, 1024, 1, 0.1, null, ct);
                    int n = trial < 0.5 ? 1024 : trial < 4 ? 2048 : 4096;
                    double peak = vk.Run(prec, true, n, 3, 0.7, v => progress(p + L.T(", pico", ", peak"), v), ct);
                    if (prec == Precision.Int8) dot = vk.UsedDot;
                    double matrix = vk.Run(prec, false, n, 3, 0.7, v => progress(p + L.T(", matriz completa", ", full matrix"), v), ct);
                    if (prec == Precision.Int8) { d.PeakInt8 = peak; d.MatrixInt8 = matrix; }
                    else { d.PeakFp16 = peak; d.MatrixFp16 = matrix; }
                }
                if (double.IsNaN(d.Equivalent)) throw new InvalidOperationException(L.T("A GPU não executa INT8.", "The GPU does not run INT8."));
                d.Method = dot ? L.T("produto escalar via Vulkan", "dot product via Vulkan") : L.T("unidades matriciais via Vulkan", "matrix units via Vulkan");
            }
        }
#endif

        public static string Report(IEnumerable<DeviceResult> devices)
        {
            var s = new StringBuilder();
            s.AppendLine($"Topímetro {typeof(Runner).Assembly.GetName().Version.ToString(3)} - {DateTime.Now.ToString(L.T("dd/MM/yyyy HH:mm", "yyyy-MM-dd HH:mm"), CultureInfo.InvariantCulture)}");
            foreach (var d in devices)
            {
                s.AppendLine().AppendLine($"{d.Kind}: {d.Name}");
                if (d.Error != null) { s.AppendLine(L.T("  Erro: ", "  Error: ") + d.Error); continue; }
                if (!d.Done) { s.AppendLine(L.T("  Não medido", "  Not measured")); continue; }
                s.AppendLine(L.T("  TOPS equivalente: ", "  Equivalent TOPS: ") + $"{Tops(d.Equivalent)} ({(d.EquivalentIsPeak ? L.T("pico INT8", "INT8 peak") : L.T("matriz INT8, pico não disponível", "INT8 matrix, peak not available"))}; {d.Method})");
                s.AppendLine("  INT8: " + PeakAndMatrix(d.PeakInt8, d.MatrixInt8));
                if (d.Gpu != null) s.AppendLine("  FP16: " + PeakAndMatrix(d.PeakFp16, d.MatrixFp16));
            }
            return s.ToString();
        }

        private static string PeakAndMatrix(double peak, double matrix) =>
            L.T("pico ", "peak ") + Tops(peak) + L.T(", matriz completa ", ", full matrix ") + Tops(matrix);

        public static string Tops(double v) =>
            double.IsNaN(v) ? "—" : v.ToString(v >= 100 ? "0" : v >= 10 ? "0.0" : "0.00", L.Culture);

        /// <summary>Sem marcas registradas nem o nome interno que o Mesa põe no fim: "Intel(R) Iris(R) Xe Graphics (ADL GT2)".</summary>
        private static string GpuName(string raw)
        {
            string name = System.Text.RegularExpressions.Regex.Replace(raw, @"\((R|TM)\)", "");
            return System.Text.RegularExpressions.Regex.Replace(name, @"\s+\([^()]*\)$", "").Trim();
        }

        private static string CpuName()
        {
            string raw = null;
#if NETFRAMEWORK
            using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0")) raw = k?.GetValue("ProcessorNameString") as string;
#else
            if (System.IO.File.Exists("/proc/cpuinfo"))
                raw = System.IO.File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name"))?.Split(new[] { ':' }, 2)[1];
#endif
            string name = string.Join(" ", (raw ?? L.T("Processador", "Processor")).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
            name = System.Text.RegularExpressions.Regex.Replace(name, @"\((R|TM)\)", "");
            return System.Text.RegularExpressions.Regex.Replace(name, @"\s+(\d+-Core Processor|CPU @ .*)$", "");
        }
    }

    /// <summary>TOPS anunciados pelos fabricantes, só da NPU.</summary>
    internal static class NpuReference
    {
        public static readonly (string Name, double Tops)[] All =
        {
            ("NPU Intel Core Ultra 100", 11),
            ("NPU AMD Ryzen 8040", 16),
            (L.T("Mínimo Copilot+ PC", "Copilot+ PC minimum"), 40),
            ("NPU Snapdragon X Elite", 45),
            ("NPU Intel Core Ultra 200V", 48),
            ("NPU AMD Ryzen AI 300", 50),
            ("NPU Snapdragon X2 Elite", 80),
        };
    }
}
