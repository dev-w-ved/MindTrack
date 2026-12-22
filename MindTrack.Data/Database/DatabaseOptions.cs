namespace MindTrack.Data.Database;

public sealed class DatabaseOptions
{
    public string DatabasePath { get; init; }
    public string BackupDirectory { get; init; }

    public DatabaseOptions(string? databasePath = null, string? backupDirectory = null)
    {
        var envDataDir = Environment.GetEnvironmentVariable("MINDTRACK_DATA_DIR");
        var baseDir = !string.IsNullOrWhiteSpace(envDataDir)
            ? envDataDir
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MindTrack");

        DatabasePath = string.IsNullOrWhiteSpace(databasePath)
            ? Path.Combine(baseDir, "mindtrack.db")
            : databasePath;

        BackupDirectory = string.IsNullOrWhiteSpace(backupDirectory)
            ? Path.Combine(baseDir, "backups")
            : backupDirectory;
    }
}
