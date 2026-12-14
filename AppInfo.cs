using System.Reflection;

namespace OpenAiChat;

/// <summary>Application name and version (the version comes from &lt;Version&gt; in OpenAiChat.csproj).</summary>
public static class AppInfo
{
    public const string Name = "OpenAI Compatible Chat";

    /// <summary>"1.1.0": major.minor.patch of the assembly version.</summary>
    public static string Version { get; } =
        Assembly.GetExecutingAssembly().GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "?";
}
