using MindTrack.Core.Models;

namespace MindTrack.Core.Services;

public static class AppCategorizer
{
    private static readonly Dictionary<string, (AppCategory Category, string FriendlyName)> KnownApps =
        new(StringComparer.OrdinalIgnoreCase)
        {
            // Productive / Development / Creation
            ["code.exe"] = (AppCategory.Productive, "Visual Studio Code"),
            ["code - insiders.exe"] = (AppCategory.Productive, "VS Code Insiders"),
            ["devenv.exe"] = (AppCategory.Productive, "Visual Studio"),
            ["rider64.exe"] = (AppCategory.Productive, "JetBrains Rider"),
            ["idea64.exe"] = (AppCategory.Productive, "IntelliJ IDEA"),
            ["pycharm64.exe"] = (AppCategory.Productive, "PyCharm"),
            ["webstorm64.exe"] = (AppCategory.Productive, "WebStorm"),
            ["cursor.exe"] = (AppCategory.Productive, "Cursor"),
            ["antigravity.exe"] = (AppCategory.Productive, "Antigravity"),
            ["windowsterminal.exe"] = (AppCategory.Productive, "Windows Terminal"),
            ["wt.exe"] = (AppCategory.Productive, "Windows Terminal"),
            ["powershell.exe"] = (AppCategory.Productive, "Windows PowerShell"),
            ["pwsh.exe"] = (AppCategory.Productive, "PowerShell"),
            ["cmd.exe"] = (AppCategory.Productive, "Command Prompt"),
            ["notion.exe"] = (AppCategory.Productive, "Notion"),
            ["obsidian.exe"] = (AppCategory.Productive, "Obsidian"),
            ["figma.exe"] = (AppCategory.Productive, "Figma"),
            ["winword.exe"] = (AppCategory.Productive, "Microsoft Word"),
            ["excel.exe"] = (AppCategory.Productive, "Microsoft Excel"),
            ["powerpnt.exe"] = (AppCategory.Productive, "Microsoft PowerPoint"),
            ["onenote.exe"] = (AppCategory.Productive, "OneNote"),
            ["notepad++.exe"] = (AppCategory.Productive, "Notepad++"),
            ["sublime_text.exe"] = (AppCategory.Productive, "Sublime Text"),
            ["postman.exe"] = (AppCategory.Productive, "Postman"),
            ["docker desktop.exe"] = (AppCategory.Productive, "Docker Desktop"),
            ["blender.exe"] = (AppCategory.Productive, "Blender"),
            ["photoshop.exe"] = (AppCategory.Productive, "Adobe Photoshop"),

            // Communication
            ["slack.exe"] = (AppCategory.Communication, "Slack"),
            ["teams.exe"] = (AppCategory.Communication, "Microsoft Teams"),
            ["ms-teams.exe"] = (AppCategory.Communication, "Microsoft Teams"),
            ["zoom.exe"] = (AppCategory.Communication, "Zoom"),
            ["outlook.exe"] = (AppCategory.Communication, "Microsoft Outlook"),
            ["olk.exe"] = (AppCategory.Communication, "Outlook"),
            ["thunderbird.exe"] = (AppCategory.Communication, "Thunderbird"),
            ["whatsapp.exe"] = (AppCategory.Communication, "WhatsApp"),
            ["telegram.exe"] = (AppCategory.Communication, "Telegram"),
            ["signal.exe"] = (AppCategory.Communication, "Signal"),

            // Social
            ["discord.exe"] = (AppCategory.Social, "Discord"),

            // Entertainment
            ["spotify.exe"] = (AppCategory.Entertainment, "Spotify"),
            ["vlc.exe"] = (AppCategory.Entertainment, "VLC Media Player"),
            ["mpv.exe"] = (AppCategory.Entertainment, "mpv"),
            ["netflix.exe"] = (AppCategory.Entertainment, "Netflix"),
            ["applemusic.exe"] = (AppCategory.Entertainment, "Apple Music"),
            ["music.ui.exe"] = (AppCategory.Entertainment, "Media Player"),

            // Gaming
            ["steam.exe"] = (AppCategory.Gaming, "Steam"),
            ["steamwebhelper.exe"] = (AppCategory.Gaming, "Steam"),
            ["epicgameslauncher.exe"] = (AppCategory.Gaming, "Epic Games"),
            ["xboxapp.exe"] = (AppCategory.Gaming, "Xbox"),
            ["battle.net.exe"] = (AppCategory.Gaming, "Battle.net"),
            ["riotclientservices.exe"] = (AppCategory.Gaming, "Riot Client"),
            ["minecraft.exe"] = (AppCategory.Gaming, "Minecraft"),
            ["valorant.exe"] = (AppCategory.Gaming, "VALORANT"),
            ["valorant-win64-shipping.exe"] = (AppCategory.Gaming, "VALORANT"),
            ["cs2.exe"] = (AppCategory.Gaming, "Counter-Strike 2"),
            ["dota2.exe"] = (AppCategory.Gaming, "Dota 2"),
            ["league of legends.exe"] = (AppCategory.Gaming, "League of Legends"),
            ["fortniteclient-win64-shipping.exe"] = (AppCategory.Gaming, "Fortnite"),
            ["eldenring.exe"] = (AppCategory.Gaming, "Elden Ring"),
            ["cyberpunk2077.exe"] = (AppCategory.Gaming, "Cyberpunk 2077"),
            ["gta5.exe"] = (AppCategory.Gaming, "Grand Theft Auto V"),
            ["robloxplayerbeta.exe"] = (AppCategory.Gaming, "Roblox"),
            ["genshinimpact.exe"] = (AppCategory.Gaming, "Genshin Impact"),
            ["obs64.exe"] = (AppCategory.Productive, "OBS Studio"),

            // Education
            ["anki.exe"] = (AppCategory.Education, "Anki"),
            ["zotero.exe"] = (AppCategory.Education, "Zotero"),
            ["mendeley.exe"] = (AppCategory.Education, "Mendeley"),
            ["calibre.exe"] = (AppCategory.Education, "Calibre"),

            // Browsers & OS Utilities (Neutral until website tracking categorizes domains)
            ["chrome.exe"] = (AppCategory.Neutral, "Google Chrome"),
            ["msedge.exe"] = (AppCategory.Neutral, "Microsoft Edge"),
            ["firefox.exe"] = (AppCategory.Neutral, "Mozilla Firefox"),
            ["brave.exe"] = (AppCategory.Neutral, "Brave"),
            ["arc.exe"] = (AppCategory.Neutral, "Arc"),
            ["opera.exe"] = (AppCategory.Neutral, "Opera"),
            ["explorer.exe"] = (AppCategory.Neutral, "File Explorer"),
            ["systemsettings.exe"] = (AppCategory.Neutral, "Windows Settings"),
            ["notepad.exe"] = (AppCategory.Neutral, "Notepad"),
            ["mspaint.exe"] = (AppCategory.Neutral, "Paint"),
            ["snippingtool.exe"] = (AppCategory.Neutral, "Snipping Tool"),
            ["taskmgr.exe"] = (AppCategory.Neutral, "Task Manager"),
            ["calc.exe"] = (AppCategory.Neutral, "Calculator"),
            ["calculatorapp.exe"] = (AppCategory.Neutral, "Calculator"),
        };

    public static AppCategory GetDefaultCategory(string executableName)
    {
        if (string.IsNullOrWhiteSpace(executableName))
            return AppCategory.Neutral;

        return KnownApps.TryGetValue(executableName.Trim(), out var info)
            ? info.Category
            : AppCategory.Neutral;
    }

    public static string ResolveFriendlyName(string executableName, string? fileDescription = null)
    {
        if (!string.IsNullOrWhiteSpace(executableName) &&
            KnownApps.TryGetValue(executableName.Trim(), out var info))
        {
            return info.FriendlyName;
        }

        if (!string.IsNullOrWhiteSpace(fileDescription))
        {
            var cleaned = fileDescription.Trim();
            if (cleaned.Length >= 2 && !cleaned.Equals(executableName, StringComparison.OrdinalIgnoreCase))
                return cleaned;
        }

        var stem = Path.GetFileNameWithoutExtension(executableName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(stem))
            return "Unknown Application";

        return char.ToUpperInvariant(stem[0]) + stem[1..];
    }
}
