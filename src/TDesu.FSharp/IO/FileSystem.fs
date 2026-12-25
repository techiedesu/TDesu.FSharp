namespace TDesu.FSharp.IO

open System

open System.IO
open System.Threading
open System.Threading.Tasks
open TDesu.FSharp.Operators

/// <namespacedoc>
///   <summary>I/O utilities: Env, File, Directory, Stream (copyUpTo), Disposable (deferStack), TemporaryFileStream.</summary>
/// </namespacedoc>
[<RequireQualifiedAccess>]
module File =
    /// <summary>
    /// Deletes a file, returning <c>Ok(())</c> on success or <c>Error(exn)</c> on failure.
    /// </summary>
    /// <param name="filePath">The path of the file to delete.</param>
    let delete filePath =
        try
            File.Delete(filePath)
            Ok()
        with e ->
            Error e

    /// Deletes a file, ignoring the result.
    let deleteIgnore = delete >> ignore

    /// Returns true if the file does not exist at the given path.
    /// <param name="path">The file path to check.</param>
    let inline notExists path = File.Exists(path) |> not

#if NET10_0_OR_GREATER
    // The longest file name everywhere: 255 bytes on Unix file systems, which is never more UTF-16 units than
    // Windows allows.
    let private maxNameBytes = 255

    let private suffixLength = ".tmp.".Length + 12

    // "<name>.tmp.<12 hex digits>" beside the target, with the name shortened when that would be too long.
    let private temporaryFor (path: string) =
        if String.IsNullOrWhiteSpace path then
            if isNull path then
                nullArg (nameof path)

            invalidArg (nameof path) "The path is empty or whitespace."

        let name = System.IO.Path.GetFileName path
        let mutable kept = name.Length

        while Text.Encoding.UTF8.GetByteCount(name.AsSpan(0, kept)) > maxNameBytes - suffixLength do
            kept <- kept - 1

        if kept > 0 && Char.IsHighSurrogate name[kept - 1] then
            kept <- kept - 1

        let id = Guid.NewGuid()

        String.Concat(
            path.AsSpan(0, path.Length - name.Length + kept),
            ".tmp.".AsSpan(),
            id.ToString("N").AsSpan(0, 12)
        )

    // Runs while another exception is propagating, which a failed delete must not replace.
    let private discard (temporary: string) =
        try
            File.Delete temporary
        with _ ->
            ()

    // Windows refuses to rename over a file while another handle has it open. Waiting briefly (127 ms in all)
    // outlasts the usual holder: a reader, an indexer, an antivirus scan.
    let private moveRetryDelays = [| 1; 2; 4; 8; 16; 32; 64 |]

    let private isHeldOpen (error: exn) =
        OperatingSystem.IsWindows()
        && (
            match error with
            | :? UnauthorizedAccessException -> true
            // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
            | :? IOException -> error.HResult &&& 0xFFFF = 32 || error.HResult &&& 0xFFFF = 33
            | _ -> false
        )

    let internal moveOver (pause: int -> unit) (temporary: string) (path: string) : unit =
        let mutable attempt = 0
        let mutable moved = false

        while not moved do
            try
                System.IO.File.Move(temporary, path, true)
                moved <- true
            with error when attempt < moveRetryDelays.Length && isHeldOpen error ->
                pause moveRetryDelays[attempt]
                attempt <- attempt + 1

    let internal moveOverAsync (pause: int -> Task) (temporary: string) (path: string) : Task =
        task {
            let mutable attempt = 0
            let mutable moved = false

            while not moved do
                try
                    System.IO.File.Move(temporary, path, true)
                    moved <- true
                with error when attempt < moveRetryDelays.Length && isHeldOpen error ->
                    do! pause moveRetryDelays[attempt]
                    attempt <- attempt + 1
        }

    /// <summary>
    /// Creates a new file for writing with no sharing, failing if anything already exists at
    /// <paramref name="path"/>. The usual <c>openTemporary</c> argument of <see cref="writeAtomic"/>.
    /// The file gets the platform's default permissions.
    /// </summary>
    /// <remarks>.NET 10 build only.</remarks>
    /// <param name="path">The file to create.</param>
    let createNew (path: string) =
        new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)

    /// <summary>
    /// <see cref="createNew"/> with the Unix permissions set at creation, so the file never exists with wider
    /// ones. The process umask can only remove bits from <paramref name="unixMode"/>. Windows ignores it: the
    /// file inherits its directory's ACL.
    /// </summary>
    /// <remarks>.NET 10 build only.</remarks>
    /// <example>
    /// <code>
    /// let ownerOnly = File.createNewWith (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
    /// File.writeAtomic ownerOnly path bytes
    /// </code>
    /// </example>
    /// <param name="unixMode">Permissions of the new file on Unix.</param>
    /// <param name="path">The file to create.</param>
    let createNewWith (unixMode: UnixFileMode) (path: string) =
        let options =
            FileStreamOptions(Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None)

        if not (OperatingSystem.IsWindows()) then
            options.UnixCreateMode <- Nullable unixMode

        new FileStream(path, options)

    /// <summary>
    /// Replaces <paramref name="path"/> with <paramref name="content"/>: the bytes are written to
    /// <c>&lt;path&gt;.tmp.&lt;12 hex digits&gt;</c> (a long file name is shortened there so that the result stays
    /// legal), flushed to disk and renamed over <paramref name="path"/>. On failure the
    /// temporary file is deleted and the original exception propagates.
    /// </summary>
    /// <remarks>
    /// <para>
    /// .NET 10 build only: <c>netstandard2.1</c> has no atomic overwriting rename.
    /// </para>
    /// <para>
    /// A reader sees the old file or the complete new one, never a missing or partial file. The content is
    /// flushed before the rename, but the directory is not (.NET cannot), so after a power loss the old file
    /// may come back, or a file that did not exist before may still be absent. A killed process leaves the old
    /// or the new file, and possibly its temporary file, which nothing sweeps.
    /// </para>
    /// <para>
    /// The result is the temporary file: it has the permissions <paramref name="openTemporary"/> gave it, and
    /// the ACL, attributes and owner of the replaced file are not carried over. A symbolic link at
    /// <paramref name="path"/> is replaced, not followed. The parent directory must exist. On Windows the
    /// rename is refused while another handle has the destination open (even with delete sharing, if it is
    /// opened at that moment) or the file is read-only. It is retried for 127 ms, after which the
    /// <see cref="System.UnauthorizedAccessException"/> or <see cref="System.IO.IOException"/> propagates and
    /// the old file stays.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// File.writeAtomic File.createNew path bytes
    /// </code>
    /// </example>
    /// <exception cref="System.ArgumentException">When <paramref name="path"/> is null, empty or whitespace.</exception>
    /// <param name="openTemporary">Creates the temporary file at the given path; it must fail if the path exists.</param>
    /// <param name="path">The file to create or replace.</param>
    /// <param name="content">The complete new content.</param>
    let writeAtomic (openTemporary: string -> FileStream) (path: string) (content: byte[]) : unit =
        if isNull content then
            nullArg (nameof content)

        let temporary = temporaryFor path
        // Outside the try: if creation fails, whatever is at that path is not ours to delete.
        let stream = openTemporary temporary
        let mutable committed = false

        try
            do
                use stream = stream
                stream.Write(content, 0, content.Length)
                stream.Flush true

            moveOver Thread.Sleep temporary path
            committed <- true
        finally
            if not committed then
                discard temporary

    /// <summary>
    /// <see cref="writeAtomic"/> with the content produced by <paramref name="write"/>: for a download, a
    /// serializer, or anything else that is not already a byte array. <paramref name="path"/> is replaced only
    /// when <paramref name="write"/> returns <c>Ok</c> and the token is not canceled once the file is on disk.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>Error</c>, an exception or a cancellation deletes the temporary file, leaves <paramref name="path"/>
    /// untouched and comes out as it went in.
    /// </para>
    /// <para>
    /// The stream belongs to this function: <paramref name="write"/> must not close it. A writer put around it
    /// has to leave it open and be flushed before <paramref name="write"/> returns.
    /// </para>
    /// </remarks>
    /// <example>
    /// Keeps a download only if it arrived complete and within bounds:
    /// <code>
    /// let! result =
    ///     File.writeAtomicWith File.createNew path ct (fun file ct -> Stream.copyUpTo maxBytes file ct body)
    /// </code>
    /// </example>
    /// <exception cref="System.ArgumentException">When <paramref name="path"/> is null, empty or whitespace.</exception>
    /// <param name="openTemporary">Creates the temporary file at the given path; it must fail if the path exists.</param>
    /// <param name="path">The file to create or replace.</param>
    /// <param name="cancellationToken">Passed to <paramref name="write"/> and observed up to the move.</param>
    /// <param name="write">Writes the new content into the temporary file.</param>
    let writeAtomicWith
        (openTemporary: string -> FileStream)
        (path: string)
        (cancellationToken: CancellationToken)
        (write: FileStream -> CancellationToken -> Task<Result<'T, 'Error>>)
        : Task<Result<'T, 'Error>> =
        let temporary = temporaryFor path

        task {
            cancellationToken.ThrowIfCancellationRequested()
            let stream = openTemporary temporary
            let mutable committed = false

            try
                let! outcome =
                    task {
                        use stream = stream
                        let! outcome = write stream cancellationToken

                        match outcome with
                        | Ok _ ->
                            do! stream.FlushAsync cancellationToken
                            stream.Flush true
                        | Error _ -> ()

                        return outcome
                    }

                match outcome with
                | Ok _ ->
                    cancellationToken.ThrowIfCancellationRequested()
                    do! moveOverAsync (fun ms -> Task.Delay(ms, cancellationToken)) temporary path
                    committed <- true
                | Error _ -> ()

                return outcome
            finally
                if not committed then
                    discard temporary
        }

    /// <summary>
    /// <see cref="writeAtomic"/> with asynchronous writes. Cancellation observed before the move leaves
    /// <paramref name="path"/> untouched and deletes the temporary file.
    /// </summary>
    /// <param name="openTemporary">Creates the temporary file at the given path; it must fail if the path exists.</param>
    /// <param name="path">The file to create or replace.</param>
    /// <param name="cancellationToken">Observed up to the move.</param>
    /// <param name="content">The complete new content.</param>
    let writeAtomicAsync
        (openTemporary: string -> FileStream)
        (path: string)
        (cancellationToken: CancellationToken)
        (content: ReadOnlyMemory<byte>)
        : Task =
        let written: Task<Result<unit, unit>> =
            writeAtomicWith
                openTemporary
                path
                cancellationToken
                (fun stream token ->
                    task {
                        do! stream.WriteAsync(content, token)
                        return Ok()
                    }
                )

        written
#endif

module Directory =
    /// Returns true if the directory does not exist at the given path.
    /// <param name="path">The directory path to check.</param>
    let notExists path = Directory.Exists(path) |> not

    /// Creates a directory (and parents) at the given path.
    /// <param name="path">The directory path to create.</param>
    let create path = %Directory.CreateDirectory(path)

[<RequireQualifiedAccess>]
module Path =
    /// Generates a random file name from a GUID (no dashes or extension).
    let getRandomFileName () =
        let g = Guid.NewGuid()
        g.ToString("N")

/// Static helper for path utilities.
[<Sealed; AbstractClass>]
type Path private () =
    /// Gets a new random file name (GUID-based, no dashes).
    static member RandomFileName = Path.getRandomFileName ()
