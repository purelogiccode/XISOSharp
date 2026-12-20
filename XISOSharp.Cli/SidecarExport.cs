using System.Text;

namespace XISOSharp.Cli;

/// <summary>
/// Atomic sidecar/export writer with dry-run, overwrite confirmation and
/// <c>.old</c> backups. Used by metadata export flags so reference sidecars are
/// never silently overwritten.
/// </summary>
internal static class SidecarExport
{
    internal static bool WriteText(
        string path,
        string text,
        bool dryRun,
        bool noBackup,
        bool assumeYes,
        bool assumeNo,
        string label) =>
        Write(path, Encoding.UTF8.GetBytes(text), dryRun, noBackup, assumeYes, assumeNo, label);

    internal static bool Write(
        string path,
        byte[] bytes,
        bool dryRun,
        bool noBackup,
        bool assumeYes,
        bool assumeNo,
        string label)
    {
        if (dryRun)
        {
            Logger.Log($"Dry run: would write {label} {path} ({bytes.Length} bytes)\n");
            return true;
        }

        bool existed = File.Exists(path);
        if (existed && !OverwritePrompt.ConfirmOverwrite(path, assumeYes, assumeNo))
        {
            return false;
        }

        string? backup = null;
        if (existed && !noBackup)
        {
            backup = path + ".old";
            if (!File.Exists(backup))
            {
                File.Copy(path, backup);
            }
            else
            {
                backup = null;
            }
        }

        string temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
            {
                // Best-effort temp cleanup.
            }

            throw;
        }

        Logger.Log(
            $"{label} written to {path} ({bytes.Length} bytes)" +
            (backup is null ? "" : $", backup {backup}") + "\n");
        return true;
    }
}
