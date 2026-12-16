using System.Text;

namespace CopilotBridge.Cli.Hosting.ClientConfig;

/// <summary>Capture the version actually replaced, then publish only into a vacant path.</summary>
internal static class PiConfigFileWriter
{
    internal static string? Write(ConfigPlan plan, Action<ConfigPlan>? beforePublish)
    {
        if (!plan.HasContentChanges) return null;
        Directory.CreateDirectory(Path.GetDirectoryName(plan.TargetPath)!);
        var temporary = plan.TargetPath + ".tmp-" + Guid.NewGuid().ToString("N");
        string? backup = null;
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var writer = new StreamWriter(new FileStream(temporary, options), new UTF8Encoding(false)))
                writer.Write(plan.NewContent);
            if (plan.OriginalContent is not null)
            {
                var destination = plan.TargetPath + ".bak";
                File.Move(plan.TargetPath, destination, overwrite: true);
                backup = destination;
                if (File.ReadAllText(backup) != plan.OriginalContent)
                    throw new ClientConfigException($"Pi configuration changed before replacement: {plan.TargetPath}. The changed version is preserved at {backup}.");
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, File.GetUnixFileMode(backup));
            }
            beforePublish?.Invoke(plan);
            // A save after capture must win instead of being overwritten.
            File.Move(temporary, plan.TargetPath, overwrite: false);
            return backup;
        }
        catch (Exception failure)
        {
            try { if (backup is not null) RestoreIfVacant(backup, plan.TargetPath); }
            catch (Exception restoreFailure)
            {
                throw new AggregateException("Pi configuration failed; the captured version remains in its backup.", failure, restoreFailure);
            }
            throw;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { /* Preserve a temporary file if another process owns it. */ }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static void Restore(ConfigPlan plan, string? backup)
    {
        var displaced = plan.TargetPath + ".rollback-" + Guid.NewGuid().ToString("N");
        try { File.Move(plan.TargetPath, displaced, overwrite: false); }
        catch (FileNotFoundException) { return; }
        try
        {
            if (File.ReadAllText(displaced) != plan.NewContent)
            {
                RestoreIfVacant(displaced, plan.TargetPath);
                return;
            }
            if (backup is not null) File.Move(backup, plan.TargetPath, overwrite: false);
            // Keep the displaced version as recovery evidence rather than
            // deleting bytes a process may still hold open for writing.
        }
        catch (Exception failure)
        {
            try { RestoreIfVacant(displaced, plan.TargetPath); }
            catch (Exception restoreFailure)
            {
                throw new AggregateException("Pi rollback could not restore a captured version.", failure, restoreFailure);
            }
            throw;
        }
    }

    private static void RestoreIfVacant(string captured, string target)
    {
        try { File.Move(captured, target, overwrite: false); }
        catch (IOException) when (File.Exists(target)) { /* Preserve both versions; the intervening save wins. */ }
    }
}
