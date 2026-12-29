using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.CloudFiles;
using KittyDrive.Sync.Safety;
using System.Net;
using System.Security.Cryptography;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;

namespace KittyDrive.Sync.Google;

public sealed partial class GoogleDrive : IUploadReceipt
{
    internal const int MultipartLimit = 256 * 1024;
    internal const int ChunkSize = 4 * 1024 * 1024;

    protected override async Task<Stream> DownloadAsync(string path, long offset, long length, Action<ServedVersion>? check, CancellationToken ct)
    {
        var node = await ResolveAsync(path, ct, true).ConfigureAwait(false) ?? throw new DriveException("RemoteMissing");
        if (node.Folder || !node.CanDownload) throw new DriveException("Permission");
        check?.Invoke(new(node.Size, node.Modified, node.Item(path).Hash));
        if (offset > node.Size) throw new DriveException("Range");
        if (offset == node.Size) return Stream.Null;
        long count = length < 0 ? node.Size - offset : Math.Min(node.Size - offset, length);
        var (reply, source) = await OpenMediaAsync(node, offset, count, ct).ConfigureAwait(false);
        return new MediaStream(this, node, offset, count, reply, source);
    }

    private async Task<(HttpResponseMessage, Stream)> OpenMediaAsync(Node node, long offset, long count, CancellationToken ct)
    {
        var revision = string.IsNullOrEmpty(node.Revision) ? "" : "/revisions/" + Uri.EscapeDataString(node.Revision);
        var url = DriveTransport.Base + $"files/{node.Id}{revision}?alt=media&supportsAllDrives=true";
        var reply = await api.SendAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(offset, offset + count - 1);
            return request;
        }, ct).ConfigureAwait(false);
        try
        {
            var range = reply.Content.Headers.ContentRange;
            if (reply.StatusCode == HttpStatusCode.PartialContent)
            {
                if (range?.Unit != "bytes" || range.From != offset || range.To != offset + count - 1 || range.Length != node.Size)
                    throw new DriveException("Range");
            }
            else if (reply.StatusCode != HttpStatusCode.OK || offset != 0 || count != node.Size)
                throw new DriveException("Range");
            if (reply.Content.Headers.ContentLength is { } n && n != count) throw new DriveException("Range");
            if (revision.Length == 0 && (await ByIdAsync(node.Id, ct).ConfigureAwait(false)).Version != node.Version)
                throw new DriveException("Changed");
            return (reply, await reply.Content.ReadAsStreamAsync(ct).ConfigureAwait(false));
        }
        catch { reply.Dispose(); throw; }
    }

    private sealed class MediaStream(GoogleDrive drive, Node node, long offset, long remaining,
        HttpResponseMessage owner, Stream source) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        private bool resumed;

        // Windows hydration uses synchronous reads. Apply the same read
        // deadline and revision checks as asynchronous verification.
        public override int Read(byte[] buffer, int start, int count) =>
            ReadAsync(buffer.AsMemory(start, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.IsEmpty || remaining == 0) return 0;
            buffer = buffer[..(int)Math.Min(buffer.Length, remaining)];
            int read;
            try { read = await ReadPartAsync(buffer, false, cancellationToken).ConfigureAwait(false); }
            catch (IOException ex) when (ex is not DriveException && !resumed &&
                !string.IsNullOrEmpty(node.Revision) && !cancellationToken.IsCancellationRequested)
            {
                // Resume once, only against the original immutable revision.
                // Never resolve the name again or splice bytes from a moving head.
                resumed = true;
                owner.Dispose();
                read = await ReadPartAsync(buffer, true, cancellationToken).ConfigureAwait(false);
            }
            offset += read;
            remaining -= read;
            return read;
        }

        private async ValueTask<int> ReadPartAsync(Memory<byte> buffer, bool reopen, CancellationToken ct)
        {
            // Windows expects progress within 60 s. Two 25 s windows leave
            // room for the host to report it; reopening shares the second one.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            try
            {
                if (reopen)
                    (owner, source) = await drive.OpenMediaAsync(node, offset, remaining, timeout.Token).ConfigureAwait(false);
                int read = await source.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException("Drive response ended before the requested range.");
                return read;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                throw new IOException("Drive download timed out.");
            }
        }
        protected override void Dispose(bool disposing) { if (disposing) owner.Dispose(); base.Dispose(disposing); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private void CheckBoundParents(string path)
    {
        if (index == null) return;
        for (var parent = Parent(path); parent.Length > 0; parent = Parent(parent))
            if (index.ObjectAt(parent) is { } parentId &&
                (!paths.TryGetValue(parent, out var folderNode) || folderNode.Id != parentId))
                throw new DriveException("MovedElsewhere");
    }

    private async Task<Node?> BeforeWriteAsync(string path, CancellationToken ct, bool renameSource = false, bool upload = false)
    {
        RequireWritable();
        if (!observed.TryGetValue(path, out var expected) && paths.TryGetValue(path, out var listed))
            expected = new(listed.Id, listed.Version, listed);
        var node = await ResolveAsync(path, ct, true).ConfigureAwait(false);
        CheckBoundParents(path);
        var bound = index?.ObjectAt(path);
        if (bound != null && node?.Id != bound)
        {
            // A second device can move the original away and reuse its name.
            // Never write to a replacement, or recreate the old path on a miss.
            if (node != null) throw new DriveException("MovedElsewhere");
            try
            {
                await ByIdAsync(bound, ct).ConfigureAwait(false);
                throw new DriveException("MovedElsewhere");
            }
            catch (DriveException ex) when (ex.Code == "RemoteMissing")
            {
                // A 404 can also mean revoked access. Keep the binding for review.
                throw new DriveException("Changed");
            }
        }
        if (renameSource && node is { Folder: false })
            CheckRenameSource(path, expected, node, bound);
        else if (expected != null && (expected.Id != node?.Id || expected.Version != node?.Version) &&
            !(upload && OnlyUploadVersionAdvanced(path, expected.File, node)))
            throw new DriveException("Changed");
        return node;
    }

    // Drive may finish processing a commit while its next edit is staged.
    // Require the same bound object, accepted bytes, immutable revision and
    // every metadata field except a strictly increasing version counter.
    private bool OnlyUploadVersionAdvanced(string path, Node? prior, Node? current) =>
        prior is { Folder: false, Revision.Length: > 0, Sha256.Length: 64 } && current != null &&
        long.TryParse(current.Version, out var next) && long.TryParse(prior.Version, out var old) &&
        next > old && (prior with { Version = current.Version }) == current &&
        index?.ObjectAt(path) == current.Id &&
        index.GetByRemotePath(path) is { IsDirectory: false, Hash: not null } row &&
        MatchesStoredContent(row, current);

    private bool HasAppliedContent(string path, Node current, string? bound)
    {
        // A list or stat can see an edit before it reaches Windows. Conversely,
        // polling can empty the listing cache after applying an edit. Only the
        // synced row for this exact object establishes the accepted content.
        if (bound != current.Id || index?.GetByRemotePath(path) is not
            { IsDirectory: false, InSync: true, Hash: not null } row) return false;
        return MatchesStoredContent(row, current);
    }

    private static bool MatchesStoredContent(FileRecord row, Node current)
    {
        if (row.Size != current.Size ||
            !string.Equals(row.Hash, "sha256:" + current.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new DriveException("Changed");
        return current.Sha256 is { Length: 64 } && current.Modified is { } time &&
            row.ModifiedUtc == time.UtcDateTime.ToString("O");
    }

    private void CheckRenameSource(string path, Snapshot? expected, Node current, string? bound)
    {
        var applied = HasAppliedContent(path, current, bound);
        if (expected == null || expected.Id == current.Id && expected.Version == current.Version) return;
        if (expected.File is not { Folder: false, Revision.Length: > 0, Sha256.Length: 64 } prior ||
            prior.Id != current.Id || !long.TryParse(current.Version, out var next) ||
            !long.TryParse(prior.Version, out var old) || next <= old)
            throw new DriveException("Changed");

        // A version-only bump after upload is harmless. A newer revision may
        // replace the old upload receipt only after its content was applied.
        if ((prior with { Version = current.Version }) == current) return;
        if (!applied || current.ParentId != prior.ParentId || current.Name != prior.Name ||
            string.IsNullOrEmpty(current.Revision) || current.Revision == prior.Revision ||
            string.Equals(current.Sha256, prior.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new DriveException("Changed");
    }

    private async Task VerifyBeforeCommitAsync(string path, Node? original, CancellationToken ct, bool upload = false)
    {
        var now = await ResolveAsync(path, ct, true).ConfigureAwait(false);
        if ((now?.Id != original?.Id || now?.Version != original?.Version) &&
            !(upload && OnlyUploadVersionAdvanced(path, original, now)))
            throw new DriveException("Changed");
    }

    // Retry by querying the same resumable session, never blindly replay a PUT.
    // A short proxy outage can span several failed CONNECTs. Cap the wait
    // for any single probe and leave longer outages to the durable queue.
    internal static TimeSpan ProbeDelay(int attempt) =>
        TimeSpan.FromMilliseconds(600 * (1 << Math.Clamp(attempt, 0, 3)));

    private sealed record UploadTarget(string Slot, string Parent, string? Id, string? Revision);
    private sealed record UploadTicket(UploadTarget Target, string Binding, string Url,
        ContentStamp? Stamp = null, string? Sha256 = null);
    private static readonly object SentSnapshot = new();

    string? IUploadReceipt.SentSnapshotHash(Exception failure) => failure.Data[SentSnapshot] as string;

    private string UploadSlot(string path) =>
        "KittyUpload:" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(RemoteKey + path)));

    private UploadTicket? PendingUpload(string slot)
    {
        var saved = index?.GetConfig(slot);
        if (string.IsNullOrEmpty(saved)) return null;
        if (UserSecret.Unprotect(saved) is not { } data ||
            JsonSerializer.Deserialize<UploadTicket>(data) is not { } ticket || ticket.Target.Slot != slot)
            throw new DriveException("Changed");
        return ticket;
    }

    void IUploadReceipt.ConfirmExistingUpload(string path, CloudItem file, LocalFileVersion? sentSnapshot)
    {
        if (index == null) return;
        CheckBoundParents(path);
        if (file.Path != path || file.IsDirectory || file.ObjectId is not { } id || file.Hash == null)
            throw new DriveException("Changed");
        var bound = index.ObjectAt(path);
        if (bound != null && bound != id) throw new DriveException("MovedElsewhere");

        // Before the first listing, the interrupted request may be the only
        // durable record of the intended parent or a previous object's ID.
        var slot = UploadSlot(path);
        var ticket = PendingUpload(slot);
        if (ticket?.Target is { } target &&
            (target.Id != null && target.Id != id || !observed.TryGetValue(path, out var seen) ||
             seen.Id != id || seen.File?.ParentId != target.Parent))
            throw new DriveException("Changed");
        if (bound == null)
        {
            index.RememberObjects([(path, id)]);
            if (index.ObjectAt(path) != id) throw new DriveException("MovedElsewhere");
        }

        // A newer local save remains dirty. Retire only the ticket for the
        // exact frozen bytes now proven committed, not an unrelated session.
        if (sentSnapshot is { } version && ticket?.Sha256 is { } checksum &&
            file.Hash.Equals("sha256:" + checksum, StringComparison.OrdinalIgnoreCase) &&
            ticket.Binding == JsonSerializer.Serialize(new { version, checksum }))
            index.RemoveConfig(slot);
    }

    internal long ReusedHashBytes { get; private set; }

    protected override bool WritesToLocalDisk => false;

    protected override async Task UploadAsync(string path, FileStream file, LocalFileVersion version,
        Action<long> progress, CancellationToken ct)
    {
        if (Recovery is not { } recovery)
        {
            await TransferAsync(path, file, version, progress, ct, null).ConfigureAwait(false);
            return;
        }
        using var snapshot = await recovery.FreezeAsync(file, version, ct).ConfigureAwait(false);
        bool committing = false;
        try
        {
            await TransferAsync(path, snapshot.Data, version, progress, ct, snapshot, () => committing = true).ConfigureAwait(false);
            RememberUpload(snapshot.Stamp, snapshot.Digest);
        }
        catch (Exception failure)
        {
            try { await snapshot.PreserveAsync().ConfigureAwait(false); }
            catch (Exception error) { throw new IOException("Recovery failed", new AggregateException(failure, error)); }
            // Keep the original failure type for the network retry policy.
            // The editor can replace the file before the next remote lookup.
            if (committing) failure.Data[SentSnapshot] = "sha256:" + snapshot.Digest;
            throw;
        }
    }

    private async Task TransferAsync(string path, Stream file, LocalFileVersion version,
        Action<long> progress, CancellationToken ct, RecoveryStore.UploadSnapshot? snapshot, Action? committing = null)
    {
        Node? current;
        try { current = await BeforeWriteAsync(path, ct, upload: true).ConfigureAwait(false); }
        catch (DriveException ex) when (index != null && Parent(path).Length > 0 &&
            ex.Code is "MovedElsewhere" or "Changed")
        {
            if (!await RecoverUploadPathAsync(path, ct).ConfigureAwait(false)) throw;
            current = await BeforeWriteAsync(path, ct, upload: true).ConfigureAwait(false);
        }
        if (current is { Folder: true } or { CanEdit: false }) throw new DriveException("Permission");
        var parent = await FolderAsync(Parent(path), ct).ConfigureAwait(false);
        if (current == null && !parent.CanAdd) throw new DriveException("Permission");
        var meta = new Dictionary<string, object> { ["modifiedTime"] = version.WriteUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture) };
        if (current == null)
        {
            meta.Add("name", Path.GetFileName(path));
            meta.Add("parents", new[] { parent.Id });
        }
        var method = current == null ? HttpMethod.Post : HttpMethod.Patch;
        var url = DriveTransport.Upload + (current == null ? "" : "/" + current.Id) + "?" + Query + "&uploadType=";
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long hashed = 0;
        var slot = UploadSlot(path);
        string? checksum = null;
        var target = new UploadTarget(slot, parent.Id, current?.Id, current?.Version);
        var ticket = PendingUpload(slot);
        if (ticket != null)
        {
            if (ticket.Target != target)
            {
                // The last PUT may have committed immediately before a crash.
                // Never retry the write against a replacement or a newer edit.
                if (ticket.Target.Parent != parent.Id || current?.Sha256 == null ||
                    ticket.Target.Id != null && ticket.Target.Id != current.Id)
                    throw new DriveException("Changed");
                if (current.Size == version.Length)
                {
                    var sum = snapshot?.Digest ?? Convert.ToHexString(await HashStreamAsync((FileStream)file, ct).ConfigureAwait(false));
                    if (sum.Equals(current.Sha256, StringComparison.OrdinalIgnoreCase) &&
                        ticket.Binding == JsonSerializer.Serialize(new { version, checksum = sum }))
                    {
                        await VerifyBeforeCommitAsync(path, current, ct).ConfigureAwait(false);
                        index!.RememberObjects([(path, current.Id)]);
                        index.RemoveConfig(slot);
                        observed[path] = new(current.Id, current.Version);
                        CheckAfterReceipt(current);
                        progress(version.Length);
                        return;
                    }
                    if (snapshot == null) file.Position = 0;
                }

                // AlreadyMade can accept a lost receipt without entering this
                // method. A subsequent edit starts a new upload only against
                // the revision now synced to disk, never the old session URL.
                if (!HasAppliedContent(path, current, index!.ObjectAt(path)))
                    throw new DriveException("Changed");
                index.RemoveConfig(slot);
                ticket = null;
            }
        }
        // An editor can replace the path while our handle still points to
        // perfectly readable old bytes (FileShare.Delete). Check both sides
        // after network waits, including the last remote metadata lookup.
        void CheckSource()
        {
            if (snapshot != null) { snapshot.Check(); return; }
            var source = (FileStream)file;
            if (LocalFileVersion.At(source.Name) != version || LocalFileVersion.Of(source.SafeFileHandle) != version)
                throw new DriveException("FileBusy");
        }

        async Task CheckTargetAsync()
        {
            CheckSource();
            await VerifyBeforeCommitAsync(path, current, ct, upload: true).ConfigureAwait(false);
            if (!paths.TryGetValue(Parent(path), out var latest) || latest.Id != parent.Id)
                throw new DriveException("MovedElsewhere");
            CheckSource();
        }

        // A small frozen image is already exact, immutable and privately
        // owned for the request lifetime. Never rent HTTP payloads from a
        // shared pool that could be reused before the transport is done.
        byte[]? frozen = snapshot != null && file is MemoryStream memory &&
            memory.TryGetBuffer(out var dataBuffer) && dataBuffer.Offset == 0 &&
            dataBuffer.Array?.LongLength == version.Length ? dataBuffer.Array : null;
        if (version.Length <= MultipartLimit)
        {
            // Small uploads fit in one bounded request. Re-create the body on
            // token renewal, never replay an ambiguous write after a timeout.
            var bytes = frozen ?? new byte[(int)version.Length];
            if (frozen == null) await file.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            await CheckTargetAsync().ConfigureAwait(false);
            digest.AppendData(bytes);
            hashed = bytes.Length;
            using var response = await api.SendAsync(() =>
            {
                CheckSource();
                var data = new ByteArrayContent(bytes);
                data.Headers.ContentType = new("application/octet-stream");
                var metadata = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(meta));
                metadata.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
                var multipart = new MultipartContent("related") { metadata, data };
                committing?.Invoke();
                return new HttpRequestMessage(method, url + "multipart") { Content = multipart };
            }, ct).ConfigureAwait(false);
            var receipt = await DriveTransport.ParseAsync(response, ct).ConfigureAwait(false);
            await CompleteAsync(receipt).ConfigureAwait(false);
            return;
        }

        // A session URL is a credential. Bind it to both endpoints and the
        // actual bytes (timestamps and sizes can be restored by a tag editor).
        ContentStamp? stamp = null;
        string? binding = null;
        Uri? location = null;
        if (index != null && version.Length > ChunkSize)
        {
            stamp = snapshot == null ? ContentStamp.Read((FileStream)file, version) : snapshot.Stamp;
            if (snapshot != null) checksum = snapshot.Digest;
            else if (stamp != null && ticket?.Stamp == stamp && ticket.Sha256 is { Length: 64 } known)
            {
                checksum = known;
                ReusedHashBytes += version.Length;
            }
            else
            {
                checksum = Convert.ToHexString(await HashStreamAsync((FileStream)file, ct).ConfigureAwait(false));
                if (stamp != null && ContentStamp.Read((FileStream)file, version) != stamp) throw new DriveException("FileBusy");
            }
            hashed = version.Length;
            binding = JsonSerializer.Serialize(new { version, checksum });
            if (ticket?.Binding == binding)
            {
                if (!Uri.TryCreate(ticket.Url, UriKind.Absolute, out location) || !DriveTransport.IsUpload(location))
                    throw new DriveException("Endpoint");
            }
        }

        async Task<Uri> BeginAsync()
        {
            using var init = await api.SendAsync(() =>
            {
                CheckSource();
                var r = new HttpRequestMessage(method, url + "resumable") { Content = JsonContent.Create(meta) };
                r.Headers.Add("X-Upload-Content-Type", "application/octet-stream");
                r.Headers.Add("X-Upload-Content-Length", version.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
                return r;
            }, ct).ConfigureAwait(false);
            var endpoint = init.Headers.Location;
            if (!DriveTransport.IsUpload(endpoint)) throw new DriveException("Endpoint");
            if (binding != null)
                index!.SetConfig(slot, UserSecret.Protect(JsonSerializer.Serialize(new UploadTicket(target, binding, endpoint!.AbsoluteUri, stamp, checksum))));
            return endpoint!;
        }

        bool restored = location != null;
        location ??= await BeginAsync();
        byte[] chunk = frozen ?? new byte[Math.Min(version.Length, ChunkSize)];
        long offset = 0;
        bool probe = restored;
        long sentThrough = 0;
        int failures = 0;
        while (offset < version.Length)
        {
            ct.ThrowIfCancellationRequested();
            CheckSource();
            int count = probe ? 0 : (int)Math.Min(chunk.Length, version.Length - offset);
            if (!probe)
            {
                sentThrough = Math.Max(sentThrough, offset + count);
                if (frozen == null)
                {
                    file.Position = offset;
                    await file.ReadExactlyAsync(chunk.AsMemory(0, count), ct).ConfigureAwait(false);
                }
                // A partial acknowledgement may rewind the next chunk. Hash
                // only the new suffix, never bytes sent twice after a retry.
                if (offset > hashed) throw new DriveException("Range");
                if (offset + count > hashed)
                {
                    int skip = (int)(hashed - offset);
                    digest.AppendData(chunk, (frozen != null ? (int)offset : 0) + skip, count - skip);
                    hashed = offset + count;
                }
            }
            HttpResponseMessage reply;
            JsonElement? committed = null;
            try
            {
                if (!probe && offset + count == version.Length)
                    await CheckTargetAsync().ConfigureAwait(false);
                reply = await api.SendAsync(() =>
                {
                    if (!probe && offset + count == version.Length)
                    {
                        CheckSource();
                        committing?.Invoke();
                    }
                    var body = new ByteArrayContent(chunk, frozen != null ? (int)offset : 0, count);
                    body.Headers.ContentType = new("application/octet-stream");
                    body.Headers.ContentRange = probe ? new(version.Length) : new(offset, offset + count - 1, version.Length);
                    return new HttpRequestMessage(HttpMethod.Put, location) { Content = body };
                }, ct, resume: true).ConfigureAwait(false);
                if ((int)reply.StatusCode != 308)
                {
                    // ResponseHeadersRead can succeed just before a disconnect.
                    // Read the commit receipt inside the network retry boundary.
                    using (reply)
                    {
                        try { committed = await DriveTransport.ParseAsync(reply, ct).ConfigureAwait(false); }
                        catch (Exception ex) when (ex is IOException and not DriveException ||
                            ex is JsonException && reply.Content.Headers.ContentLength == null)
                        {
                            // A reset may surface as plain IOException. For a
                            // close-delimited body, EOF can instead truncate JSON.
                            // Query the session; never infer success from headers.
                            ct.ThrowIfCancellationRequested();
                            throw new HttpRequestException("Drive upload receipt interrupted");
                        }
                    }
                }
            }
            catch (DriveException ex) when (restored && probe && ex.Code is "RemoteMissing" or "Expired")
            {
                await VerifyBeforeCommitAsync(path, current, ct).ConfigureAwait(false);
                location = await BeginAsync().ConfigureAwait(false);
                restored = probe = false;
                continue;
            }
            catch (Exception ex) when (ex is HttpRequestException or HttpIOException or OperationCanceledException or DriveException { Code: "RateLimit" }
                                        && !ct.IsCancellationRequested && failures < 7)
            {
                // One dropped response is common. Only a failed follow-up
                // query warrants publishing a recovery copy.
                if (probe && failures > 0 && checksum != null && snapshot != null)
                {
                    await snapshot.PreserveAsync().ConfigureAwait(false);
                    file = snapshot.Data;
                }
                await Task.Delay(ProbeDelay(failures++), ct).ConfigureAwait(false);
                probe = true;
                continue;
            }
            if (committed is { } receipt)
            {
                await CompleteAsync(receipt).ConfigureAwait(false);
                return;
            }
            using (reply)
            {
                long next = 0;
                if (reply.Headers.TryGetValues("Range", out var values))
                {
                    if (values.Skip(1).Any() || !RangeHeaderValue.TryParse(values.First(), out var ack) ||
                        !ack.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) || ack.Ranges.Count != 1 ||
                        ack.Ranges.First() is not { From: 0, To: { } last } || last >= version.Length)
                        throw new DriveException("Range");
                    next = last + 1;
                }
                if (restored) sentThrough = next;
                restored = false;
                // A shorter prefix would replay acknowledged bytes and could cycle
                // forever as each apparent advance resets the retry budget.
                if (next < offset || next > hashed || next > sentThrough) throw new DriveException("Range");
                if (!probe && (next > offset + count || next == offset && ++failures > 3)) throw new DriveException("Range");
                if (next > offset) failures = 0;
                offset = next;
                progress(offset);
                probe = false;
            }
        }
        throw new DriveException("Incomplete");

        async Task CompleteAsync(JsonElement receipt)
        {
            Node sent = Decode(receipt);
            if (sent.Folder || sent.Name != Path.GetFileName(path) || sent.ParentId != parent.Id ||
                sent.Size != version.Length || current != null && current.Id != sent.Id)
                throw new DriveException("Changed");
            if (sent.Sha256 == null)
            {
                // A matching name and length do not prove which bytes committed.
                // Re-read only this object, never replay the write or adopt a later revision.
                var latest = await ByIdAsync(sent.Id, ct).ConfigureAwait(false);
                if (latest.Version != sent.Version || latest.Revision != sent.Revision || latest.Folder ||
                    latest.Name != sent.Name || latest.ParentId != sent.ParentId || latest.Size != sent.Size)
                    throw new DriveException("Changed");
                if (latest.Sha256 == null) throw new DriveException("Incomplete");
                sent = latest;
            }
            if (hashed != version.Length ||
                !string.Equals(sent.Sha256, checksum ?? Convert.ToHexString(digest.GetHashAndReset()), StringComparison.OrdinalIgnoreCase))
                throw new DriveException("Changed");
            index?.RememberObjects([(path, sent.Id)]);
            if (index != null && (checksum != null || ticket != null)) index.RemoveConfig(slot);
            Remember(path, sent);
            observed[path] = new(sent.Id, sent.Version, sent);
            CheckAfterReceipt(sent);
            progress(sent.Size);
        }

        void CheckAfterReceipt(Node sent)
        {
            if (snapshot == null) return;
            try { snapshot.Check(); }
            catch (DriveException e) when (e.Code == "FileBusy" && !sent.Folder &&
                sent.Name == Path.GetFileName(path) && sent.ParentId == parent.Id && sent.Size == version.Length &&
                sent.Sha256 != null && snapshot.Digest.Equals(sent.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                // Keep FileBusy for direct callers and preserve the frozen
                // recovery copy. The engine can now distinguish this commit
                // from a conflicting edit made on a different machine.
                throw new DriveException("FileBusy", e) { ConfirmedUpload = sent.Item(path) };
            }
        }
    }
}
