namespace OpenAiChat;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        // legacy code pages (windows-1250, iso-8859-2, ...) for fetched web pages
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}