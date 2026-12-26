using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace Topimetro
{
    internal static class Program
    {
        /// <summary>
        /// Sem argumentos abre a janela; "--report arquivo.txt" (ou --relatorio) mede tudo e grava o resultado.
        /// No Linux, "--report" sem arquivo (ou sem ambiente gráfico) escreve no terminal.
        /// </summary>
        [STAThread]
        private static int Main(string[] args)
        {
#if NETFRAMEWORK
            if (args.Length == 2 && (args[0] == "--report" || args[0] == "--relatorio")) return Report(args[1]);
            System.Windows.Forms.Application.EnableVisualStyles();
            System.Windows.Forms.Application.SetCompatibleTextRenderingDefault(false);
            System.Windows.Forms.Application.Run(new MainForm());
            return 0;
#else
            var rest = new List<string>(args);
            Runner.SoftwareGpus = rest.Remove("--software-gpu") | rest.Remove("--gpu-por-software");
            VulkanBench.IgnoreMatrixUnits = rest.Remove("--no-matrix-units") | rest.Remove("--sem-matricial");
            bool report = rest.Remove("--report") | rest.Remove("--relatorio");
            if (rest.Count > (report ? 1 : 0))
            {
                Console.Error.WriteLine(L.T(
                    "Uso: topimetro [--relatorio [arquivo.txt]]\nTestes: --sem-matricial usa o shader comum na GPU; --gpu-por-software inclui o Vulkan por CPU.",
                    "Usage: topimetro [--report [file.txt]]\nTesting: --no-matrix-units uses the ordinary shader on the GPU; --software-gpu includes CPU-based Vulkan."));
                return 2;
            }
            if (!report)
            {
                if (LinuxWindow.TryRun()) return 0;
                Console.Error.WriteLine(L.T("Sem ambiente gráfico ou GTK 3; medindo no terminal.\n", "No graphical environment or GTK 3; measuring in the terminal.\n"));
            }
            return Report(rest.Count == 1 ? rest[0] : null);
#endif
        }

        /// <param name="path">null = terminal.</param>
        private static int Report(string path)
        {
            var devices = Runner.Devices(out string gpuError);
            foreach (var d in devices)
            {
                if (path == null) Console.Error.WriteLine(L.T("Medindo ", "Measuring ") + d.Name + "...");
                Runner.Run(d, (s, v) => { }, CancellationToken.None);
            }
            string text = Runner.Report(devices) + (gpuError == null ? "" : Environment.NewLine + "GPU: " + gpuError + Environment.NewLine);
            if (path == null) Console.WriteLine(text);
            else File.WriteAllText(path, text, new UTF8Encoding(Environment.OSVersion.Platform == PlatformID.Win32NT));   // BOM só no Windows
            return gpuError == null && devices.TrueForAll(d => d.Error == null) ? 0 : 1;
        }
    }
}
