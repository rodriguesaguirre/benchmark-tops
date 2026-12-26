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
        /// Sem argumentos abre a janela; "--relatorio arquivo.txt" mede tudo e grava o resultado.
        /// No Linux, "--relatorio" sem arquivo (ou sem ambiente gráfico) escreve no terminal.
        /// </summary>
        [STAThread]
        private static int Main(string[] args)
        {
#if NETFRAMEWORK
            if (args.Length == 2 && args[0] == "--relatorio") return Report(args[1]);
            System.Windows.Forms.Application.EnableVisualStyles();
            System.Windows.Forms.Application.SetCompatibleTextRenderingDefault(false);
            System.Windows.Forms.Application.Run(new MainForm());
            return 0;
#else
            // O programa vai sem os dados de idioma do .NET; do português só faltaria a vírgula decimal.
            var pt = (System.Globalization.CultureInfo)System.Globalization.CultureInfo.InvariantCulture.Clone();
            pt.NumberFormat.NumberDecimalSeparator = ",";
            System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.CurrentCulture = pt;

            var rest = new List<string>(args);
            Runner.SoftwareGpus = rest.Remove("--gpu-por-software");
            VulkanBench.IgnoreMatrixUnits = rest.Remove("--sem-matricial");
            bool report = rest.Remove("--relatorio");
            if (rest.Count > (report ? 1 : 0))
            {
                Console.Error.WriteLine("Uso: topimetro [--relatorio [arquivo.txt]]\n" +
                    "Testes: --sem-matricial usa o shader comum na GPU; --gpu-por-software inclui o Vulkan por CPU.");
                return 2;
            }
            if (!report)
            {
                if (LinuxWindow.TryRun()) return 0;
                Console.Error.WriteLine("Sem ambiente gráfico ou GTK 3; medindo no terminal.\n");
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
                if (path == null) Console.Error.WriteLine("Medindo " + d.Name + "...");
                Runner.Run(d, (s, v) => { }, CancellationToken.None);
            }
            string text = Runner.Report(devices) + (gpuError == null ? "" : Environment.NewLine + "GPU: " + gpuError + Environment.NewLine);
            if (path == null) Console.WriteLine(text);
            else File.WriteAllText(path, text, new UTF8Encoding(Environment.OSVersion.Platform == PlatformID.Win32NT));   // BOM só no Windows
            return gpuError == null && devices.TrueForAll(d => d.Error == null) ? 0 : 1;
        }
    }
}
