namespace OpenCfDrive.Core.CloudFiles;

// Counts confirmed files only. In-flight byte counters can reset on retries.
public readonly record struct UploadProgress(long Files, long TotalFiles, long Bytes, long TotalBytes);

internal sealed class UploadBatch
{
    private readonly object _gate = new();
    private long _files, _totalFiles, _bytes, _totalBytes;

    public void Plan(long length)
    {
        lock (_gate)
        {
            _totalFiles++;
            _totalBytes += length;
        }
    }

    public void Complete(long length)
    {
        lock (_gate)
        {
            _files++;
            _bytes += length;
        }
    }

    public UploadProgress Snapshot()
    {
        lock (_gate)
        {
            // A file can grow or shrink after planning. Final bytes are authoritative.
            return new(_files, _totalFiles, _bytes, _files == _totalFiles ? _bytes : Math.Max(_bytes, _totalBytes));
        }
    }
}
