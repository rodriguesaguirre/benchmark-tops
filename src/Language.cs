using System;
using System.Globalization;

namespace Topimetro
{
    /// <summary>Idioma do programa: português quando o sistema está em português; inglês nos demais.</summary>
    internal static class L
    {
        // TOPIMETRO_LANG=pt ou en força o idioma, para testes e capturas de tela.
        public static readonly bool Portuguese =
            (Environment.GetEnvironmentVariable("TOPIMETRO_LANG") ?? SystemLanguage()).StartsWith("pt", StringComparison.OrdinalIgnoreCase);

        /// <summary>Números no mesmo idioma dos textos.</summary>
        public static readonly CultureInfo Culture = PickCulture();

        public static string T(string portuguese, string english) => Portuguese ? portuguese : english;

#if NETFRAMEWORK
        private static string SystemLanguage() => CultureInfo.CurrentUICulture.Name;

        private static CultureInfo PickCulture() =>
            CultureInfo.CurrentCulture.Name.StartsWith(Portuguese ? "pt" : "en", StringComparison.OrdinalIgnoreCase)
                ? CultureInfo.CurrentCulture : CultureInfo.GetCultureInfo(Portuguese ? "pt-BR" : "en-US");
#else
        // O programa vai sem os dados de idioma do .NET, então lê as variáveis na ordem do gettext.
        private static string SystemLanguage()
        {
            string locale = "";
            foreach (string name in new[] { "LC_ALL", "LC_MESSAGES", "LANG" })
            {
                locale = Environment.GetEnvironmentVariable(name);
                if (!string.IsNullOrEmpty(locale)) break;
            }
            locale = locale ?? "";
            string list = Environment.GetEnvironmentVariable("LANGUAGE");
            bool neutral = locale.Length == 0 || locale == "POSIX" || locale == "C" || locale.StartsWith("C.");
            return !neutral && !string.IsNullOrEmpty(list) ? list : locale;
        }

        // Do português só faltaria a vírgula decimal.
        private static CultureInfo PickCulture()
        {
            var c = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            if (Portuguese) c.NumberFormat.NumberDecimalSeparator = ",";
            return c;
        }
#endif
    }
}
