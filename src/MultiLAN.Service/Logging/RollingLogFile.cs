using System.Globalization;

namespace MultiLAN.Service.Logging;

/// <summary>
/// Appends lines to <c>service-NNNNNN.jsonl</c> (the highest number is the current file) and keeps
/// at most <c>maxFiles</c> files of at most <c>maxFileBytes</c> each. Files are never renamed, so a
/// reader that has an old file open cannot break the rotation. A restart continues the current
/// file: a service in a restart loop must not rotate the evidence away.
///
/// Not thread-safe. Every method may throw I/O errors; after one the next call starts over.
/// </summary>
internal sealed class RollingLogFile(string directory, long maxFileBytes, int maxFiles) : IDisposable
{
    private const string Prefix = "service-";
    private const string Extension = ".jsonl";

    private FileStream? _stream;
    private long _number;

    /// <param name="line">One line including its newline, no longer than the file limit.</param>
    public void Append(byte[] line)
    {
        try
        {
            _stream ??= OpenCurrent();
            if (_stream.Length > 0 && _stream.Length + line.Length > maxFileBytes)
            {
                Dispose();
                Prune(maxFiles - 1);
                _stream = Open(_number + 1, FileMode.CreateNew);
            }
            _stream.Write(line);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _stream?.Dispose();
        _stream = null;
    }

    private FileStream OpenCurrent()
    {
        Directory.CreateDirectory(directory);
        Prune(maxFiles);
        List<long> numbers = ListNumbers();
        FileStream stream = Open(numbers.Count > 0 ? numbers[^1] : 1, FileMode.OpenOrCreate);
        try
        {
            if (stream.Length > 0)
            {
                // A crash or a full disk can leave half a line behind; keep it from swallowing the next one.
                stream.Seek(-1, SeekOrigin.End);
                if (stream.ReadByte() != '\n' && stream.Length < maxFileBytes) stream.WriteByte((byte)'\n');
            }
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private FileStream Open(long number, FileMode mode)
    {
        // Unbuffered: a written line survives a killed process. FileShare.Read: evidence can be read
        // while the service runs, but a second process cannot write to the same file.
        var stream = new FileStream(PathOf(number), mode, FileAccess.ReadWrite, FileShare.Read, bufferSize: 0);
        _number = number;
        return stream;
    }

    /// <summary>Deletes the oldest files. Throws when that fails, because the limit is a hard one.</summary>
    private void Prune(int keep)
    {
        List<long> numbers = ListNumbers();
        for (int i = 0; i < numbers.Count - keep; i++)
            File.Delete(PathOf(numbers[i]));
    }

    private List<long> ListNumbers()
    {
        var numbers = new List<long>();
        foreach (string path in Directory.EnumerateFiles(directory, Prefix + "*" + Extension))
        {
            // Only names this class produces: other files in the directory are never touched.
            if (long.TryParse(Path.GetFileNameWithoutExtension(path).AsSpan(Prefix.Length),
                    NumberStyles.None, CultureInfo.InvariantCulture, out long number)
                && number < long.MaxValue
                && PathOf(number) == Path.Combine(directory, Path.GetFileName(path)))
                numbers.Add(number);
        }
        numbers.Sort();
        return numbers;
    }

    private string PathOf(long number)
        => Path.Combine(directory, Prefix + number.ToString("D6", CultureInfo.InvariantCulture) + Extension);
}
