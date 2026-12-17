// The helper's own log: %LOCALAPPDATA%\ITCC\helper.log (the user's profile; it holds no secrets, only what the helper did),
// one UTC line per event, kept below 1 MB (the old file becomes helper.log.1). Writing never fails the helper.
using System.Globalization;

namespace Itcc.Helper;

internal sealed class HelperLog
{
    private const long MaxBytes = 1024 * 1024;
    private readonly object _gate = new();
    private readonly string _file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ITCC", "helper.log");

    public void Write(string line)
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                if (File.Exists(_file) && new FileInfo(_file).Length > MaxBytes) File.Move(_file, _file + ".1", overwrite: true);
                File.AppendAllText(_file, string.Create(CultureInfo.InvariantCulture, $"{DateTimeOffset.UtcNow:yyyy-MM-dd'T'HH:mm:ss'Z'} {line}{Environment.NewLine}"));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // nowhere to write: carry on without a log
            }
        }
    }
}
