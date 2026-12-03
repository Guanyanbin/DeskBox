using System;
using System.Globalization;

namespace DeskBox
{
    public static class Loc
    {
        private static bool _isChinese = DetectSystemChinese();

        public static bool IsChinese
        {
            get { return _isChinese; }
        }

        public static bool DetectSystemChinese()
        {
            try
            {
                string uiName = CultureInfo.CurrentUICulture.Name ?? "";
                return uiName.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static void SetLanguage(string langSetting)
        {
            if (string.Equals(langSetting, "zh", StringComparison.OrdinalIgnoreCase))
            {
                _isChinese = true;
            }
            else if (string.Equals(langSetting, "en", StringComparison.OrdinalIgnoreCase))
            {
                _isChinese = false;
            }
            else
            {
                // Auto / Follow system: Chinese for zh-* locales, English fallback for all other locales
                _isChinese = DetectSystemChinese();
            }
        }

        public static string T(string zh, string en)
        {
            return _isChinese ? zh : en;
        }

        public static string F(string zhFmt, string enFmt, params object[] args)
        {
            return string.Format(_isChinese ? zhFmt : enFmt, args);
        }
    }
}
