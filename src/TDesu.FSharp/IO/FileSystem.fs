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

    // File.Move(source, destination, overwrite) is newer than netstandard2.1, and File.Replace is not a
    // substitute: it needs an existing destination and can leave it missing when interrupted on Windows.
    let private moveOverwrite =
        lazy
            (match typeof<System.IO.File>.GetMethod("Move", [| typeof<string>; typeof<string>; typeof<bool> |]) with
             | null -> raise (PlatformNotSupportedException "This runtime has no File.Move with overwrite.")
             | move ->
                 Delegate.CreateDelegate(typeof<Action<string, string, bool>>, move) :?> Action<string, string, bool>)

    let private temporaryFor (path: string) =
        let id = Guid.NewGuid()
        path + ".tmp." + id.ToString("N")

    // Runs while another exception is propagating, which a failed delete must not replace.
    let private discard (temporary: string) =
        try
            File.Delete temporary
        with _ ->
            ()

    /// <summary>
    /// Creates a new file for writing with no sharing, failing if anything already exists at
    /// <paramref name="path"/>. The default <c>openTemporary</c> argument of <see cref="writeAtomic"/>.
    /// </summary>
    /// <remarks>
    /// The file gets the platform's default permissions. To restrict them on Unix, pass your own function that
    /// opens with <c>FileStreamOptions.UnixCreateMode</c> (.NET 7+, which this library's
    /// <c>netstandard2.1</c> target cannot reach).
    /// </remarks>
    /// <param name="path">The file to create.</param>
    let createNew (path: string) =
        new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)

    /// <summary>
    /// Replaces <paramref name="path"/> with <paramref name="content"/> so that a reader, or a process restarted
    /// after a crash, sees either the old file or the complete new one. The bytes are written to
    /// <c>path + ".tmp.&lt;guid&gt;"</c>, flushed to disk and moved over <paramref name="path"/>; on failure the
    /// temporary file is deleted and the original exception propagates.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The parent directory must exist. The new file carries the permissions <paramref name="openTemporary"/>
    /// gave it, not those of the file it replaces. A process that dies mid-write leaves its temporary file
    /// behind. .NET cannot flush the directory, so a power loss may still bring back the old file.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// File.writeAtomic File.createNew path bytes
    ///
    /// // owner-only on Unix, from a .NET 7+ application
    /// let ownerOnly (temporary: string) =
    ///     let options = FileStreamOptions(Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None)
    ///     if not (OperatingSystem.IsWindows()) then
    ///         options.UnixCreateMode &lt;- UnixFileMode.UserRead ||| UnixFileMode.UserWrite
    ///     new FileStream(temporary, options)
    /// </code>
    /// </example>
    /// <exception cref="System.PlatformNotSupportedException">The runtime has no overwriting move (before .NET Core 3.0).</exception>
    /// <param name="openTemporary">Creates the temporary file at the given path; it must fail if the path exists.</param>
    /// <param name="path">The file to create or replace.</param>
    /// <param name="content">The complete new content.</param>
    let writeAtomic (openTemporary: string -> FileStream) (path: string) (content: byte[]) : unit =
        if isNull path then
            nullArg (nameof path)

        if isNull content then
            nullArg (nameof content)

        let move = moveOverwrite.Force()
        let temporary = temporaryFor path
        // Outside the try: if creation fails, whatever is at that path is not ours to delete.
        let stream = openTemporary temporary
        let mutable committed = false

        try
            do
                use stream = stream
                stream.Write(content, 0, content.Length)
                stream.Flush true

            move.Invoke(temporary, path, true)
            committed <- true
        finally
            if not committed then
                discard temporary

    /// <summary>
    /// <see cref="writeAtomic"/> with asynchronous writes. Cancellation observed before the move leaves
    /// <paramref name="path"/> untouched and deletes the temporary file.
    /// </summary>
    /// <param name="openTemporary">Creates the temporary file at the given path; it must fail if the path exists.</param>
    /// <param name="path">The file to create or replace.</param>
    /// <param name="content">The complete new content.</param>
    /// <param name="cancellationToken">Observed up to the move.</param>
    let writeAtomicAsync
        (openTemporary: string -> FileStream)
        (path: string)
        (content: ReadOnlyMemory<byte>)
        (cancellationToken: CancellationToken)
        : Task =
        if isNull path then
            nullArg (nameof path)

        task {
            cancellationToken.ThrowIfCancellationRequested()
            let move = moveOverwrite.Force()
            let temporary = temporaryFor path
            let stream = openTemporary temporary
            let mutable committed = false

            try
                do!
                    task {
                        use stream = stream
                        do! stream.WriteAsync(content, cancellationToken)
                        do! stream.FlushAsync cancellationToken
                        stream.Flush true
                    }

                cancellationToken.ThrowIfCancellationRequested()
                move.Invoke(temporary, path, true)
                committed <- true
            finally
                if not committed then
                    discard temporary
        }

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
