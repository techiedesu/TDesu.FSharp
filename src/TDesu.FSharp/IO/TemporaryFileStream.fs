namespace TDesu.FSharp.IO

open System
open System.IO
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks

/// A Stream backed by a temporary file that is deleted on Dispose (unless opted out). When
/// tempFileName is omitted, the file is new and its own: on Unix it is created by
/// Path.GetTempFileName, readable and writable by its owner only, and reopened (the sticky temporary
/// directory keeps other users from replacing it in between); on Windows a random name is opened with
/// FileMode.CreateNew, which fails instead of opening anything that already exists there.
/// When tempFileName is supplied explicitly, it is opened exactly as any other
/// FileStream would open it, including following a symlink/reparse point at that path --
/// netstandard2.1 has no portable way to refuse that (it needs platform-specific flags no
/// FileOptions value exposes), so never derive an explicit tempFileName from untrusted input.
/// <param name="tempFileName">Optional path for the temporary file; defaults to an atomically-created file in the system temp directory.</param>
/// <param name="doNotDeleteFileAfterDispose">When true, the backing file is kept on disk after Dispose.</param>
type TemporaryFileStream(?tempFileName, ?doNotDeleteFileAfterDispose) =
    inherit Stream()

    // FileOptions.DeleteOnClose makes the OS delete the backing file the instant the handle closes,
    // by any route: an explicit Dispose/DisposeAsync, or the finalizer that runs if the caller
    // forgets both — the inner FileStream's SafeFileHandle is a CriticalFinalizerObject and releases
    // the handle (triggering the delete) even when nothing here ran. That replaces a separate
    // File.Delete call entirely, so there is no leftover delete whose failure needs swallowing.
    let fileOptions =
        if doNotDeleteFileAfterDispose = Some true then
            FileOptions.None
        else
            FileOptions.DeleteOnClose

    /// Generates a candidate path and opens it with CreateNew, retrying a bounded number of times
    /// if the candidate was already taken — the two steps together are what make this atomic:
    /// nothing between "pick a name" and "the file now exists and is ours" can observe or race a
    /// path this function chose.
    let createAtomically () =
        let rec attempt attemptsLeft =
            let candidate =
                Path.Combine(Path.GetTempPath(), TDesu.FSharp.IO.Path.getRandomFileName () + ".tmp")

            try
                candidate,
                new FileStream(candidate, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, fileOptions)
            with :? IOException when attemptsLeft > 0 ->
                attempt (attemptsLeft - 1)

        if RuntimeInformation.IsOSPlatform OSPlatform.Windows then
            attempt 4
        else
            // mkstemp creates the file readable by its owner only, which netstandard2.1 cannot ask FileStream
            // for. Reopening it is safe: /tmp is sticky, so no other user can replace it in between.
            let reserved = System.IO.Path.GetTempFileName()
            let mutable opened = false

            try
                let stream =
                    new FileStream(reserved, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 4096, fileOptions)

                opened <- true
                reserved, stream
            finally
                if not opened then
                    File.Delete reserved

    let path, file =
        match tempFileName with
        | Some p -> p, new FileStream(p, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 4096, fileOptions)
        | None -> createAtomically ()

    override this.CanRead = file.CanRead

    override this.CanSeek = file.CanSeek

    override this.CanWrite = file.CanWrite

    override this.Length = file.Length

    override this.Position
        with get () = file.Position
        and set value = file.Position <- value

    /// Gets the full path of the temporary file backing this stream.
    member this.FileName = path

    override this.Flush() = file.Flush()

    override this.FlushAsync(ct: CancellationToken) = file.FlushAsync(ct)

    override this.Read(buffer, offset, count) = file.Read(buffer, offset, count)

    override this.Read(buffer: Span<byte>) = file.Read(buffer)

    override this.ReadAsync(buffer, offset, count, ct) =
        file.ReadAsync(buffer, offset, count, ct)

    override this.ReadAsync(buffer: Memory<byte>, ct: CancellationToken) = file.ReadAsync(buffer, ct)

    override this.Seek(offset, origin) = file.Seek(offset, origin)

    override this.SetLength(value) = file.SetLength(value)

    override this.Write(buffer, offset, count) = file.Write(buffer, offset, count)

    override this.Write(buffer: ReadOnlySpan<byte>) = file.Write(buffer)

    override this.WriteAsync(buffer, offset, count, ct) =
        file.WriteAsync(buffer, offset, count, ct)

    override this.WriteAsync(buffer: ReadOnlyMemory<byte>, ct: CancellationToken) = file.WriteAsync(buffer, ct)

    override this.Dispose(disposing) =
        if disposing then
            file.Dispose()

        base.Dispose(disposing)

    override this.DisposeAsync() : ValueTask = file.DisposeAsync()
