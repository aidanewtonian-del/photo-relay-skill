using System.Globalization;

namespace PhotoRelay;

// Keep the UI preference independent of pairing, network selection and phone sessions.
internal static class DesktopLanguage
{
    private static string FileName => Path.Combine(Paths.Root, "ui-language.txt");

    public static bool English()
    {
        try
        {
            if (File.Exists(FileName))
            {
                switch (File.ReadAllText(FileName).Trim())
                {
                    case "en": return true;
                    case "zh-CN": return false;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName != "zh";
    }

    public static bool Save(bool english)
    {
        try
        {
            string temp = FileName + ".tmp";
            File.WriteAllText(temp, english ? "en" : "zh-CN");
            File.Move(temp, FileName, true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
