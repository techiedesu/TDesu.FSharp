namespace TDesu.FSharp.Tests

open System
open System.IO
open System.Threading
open NUnit.Framework
open TDesu.FSharp.Operators
open TDesu.FSharp.IO

#if NET10_0_OR_GREATER
/// Writes half of what it is given, then fails or cancels.
type private InterruptedStream(path: string, interrupt: unit -> unit) =
    inherit FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)

    override _.Write(buffer: byte[], offset: int, count: int) =
        base.Write(buffer, offset, count / 2)
        interrupt ()

    override _.WriteAsync(buffer: ReadOnlyMemory<byte>, _: CancellationToken) =
        base.Write(buffer.Span.Slice(0, buffer.Length / 2))
        interrupt ()
        Threading.Tasks.ValueTask()

[<TestFixture>]
type FileWriteAtomicTests() =

    let withDirectory (test: string -> unit) =
        let dir, cleanup = Disposable.tempDir ()

        try
            test dir
        finally
            cleanup.Dispose()

    let files dir =
        System.IO.Directory.GetFiles dir |> Array.map System.IO.Path.GetFileName

    [<Test>]
    member _.``creates a missing file and then replaces it with shorter content``() =
        withDirectory (fun dir ->
            let path = System.IO.Path.Combine(dir, "state")

            File.writeAtomic File.createNew path [| 1uy; 2uy; 3uy |]
            equals (System.IO.File.ReadAllBytes path) [| 1uy; 2uy; 3uy |]

            (File.writeAtomicAsync File.createNew path CancellationToken.None (ReadOnlyMemory [| 9uy |]))
                .GetAwaiter()
                .GetResult()

            equals (System.IO.File.ReadAllBytes path) [| 9uy |]
            equals (files dir) [| "state" |]
        )

    [<Test>]
    member _.``a failed write keeps the old file, deletes the temporary one and reports the write failure``() =
        withDirectory (fun dir ->
            let path = System.IO.Path.Combine(dir, "state")
            System.IO.File.WriteAllBytes(path, [| 7uy |])

            let failing (temporary: string) =
                new InterruptedStream(temporary, fun () -> raise (IOException "disk full")) :> FileStream

            let error =
                Assert.Throws<IOException>(fun () -> File.writeAtomic failing path [| 1uy; 2uy |])

            equals error.Message "disk full"
            equals (System.IO.File.ReadAllBytes path) [| 7uy |]
            equals (files dir) [| "state" |]
        )

    [<Test>]
    member _.``a failed move deletes the temporary file``() =
        withDirectory (fun dir ->
            let path = System.IO.Path.Combine(dir, "occupied")
            %System.IO.Directory.CreateDirectory path

            %Assert.Catch(fun () -> File.writeAtomic File.createNew path [| 1uy |])

            equals (files dir) [||]
        )

    [<Test>]
    member _.``cancellation during the write keeps the old file and leaves no temporary file``() =
        withDirectory (fun dir ->
            let path = System.IO.Path.Combine(dir, "state")
            System.IO.File.WriteAllBytes(path, [| 7uy |])
            use cts = new CancellationTokenSource()

            let cancelling (temporary: string) =
                new InterruptedStream(temporary, fun () -> cts.Cancel()) :> FileStream

            %Assert.CatchAsync<OperationCanceledException>(fun () ->
                File.writeAtomicAsync cancelling path cts.Token (ReadOnlyMemory [| 1uy; 2uy |])
            )

            equals (System.IO.File.ReadAllBytes path) [| 7uy |]
            equals (files dir) [| "state" |]
        )

    [<Test>]
    member _.``a reader never finds the destination missing or partial while it is replaced``() =
        withDirectory (fun dir ->
            let path = System.IO.Path.Combine(dir, "state")
            let content = Array.create 4096 1uy
            File.writeAtomic File.createNew path content
            let mutable stop = false
            let mutable missing = 0
            let mutable partial = 0
            let mutable replaced = 0
            use started = new ManualResetEventSlim()

            let reader =
                Thread(fun () ->
                    while not (Volatile.Read &stop) do
                        try
                            use stream =
                                new FileStream(
                                    path,
                                    FileMode.Open,
                                    FileAccess.Read,
                                    FileShare.ReadWrite ||| FileShare.Delete
                                )

                            if stream.Length <> int64 content.Length then
                                partial <- partial + 1
                        with
                        | :? FileNotFoundException -> missing <- missing + 1
                        // Windows may refuse an open that collides with the rename; the file is still there.
                        | :? UnauthorizedAccessException
                        | :? IOException -> ()

                        started.Set()
                )

            reader.Start()
            started.Wait()

            try
                for _ in 1..300 do
                    try
                        File.writeAtomic File.createNew path content
                        replaced <- replaced + 1
                    with :? UnauthorizedAccessException ->
                        // Windows refuses the rename while the reader holds the file.
                        ()
            finally
                Volatile.Write(&stop, true)
                reader.Join()

            equals missing 0
            equals partial 0
            isTrue (replaced > 0)
            equals (files dir) [| "state" |]
        )

    [<Test>]
    member _.``the replaced file has the permissions of the new one, not of the old``() =
        if OperatingSystem.IsWindows() then
            Assert.Ignore "Unix permissions"
        else
            withDirectory (fun dir ->
                let path = System.IO.Path.Combine(dir, "state")
                let ownerOnly = UnixFileMode.UserRead ||| UnixFileMode.UserWrite
                File.writeAtomic (File.createNewWith (ownerOnly ||| UnixFileMode.OtherRead)) path [| 1uy |]

                File.writeAtomic (File.createNewWith ownerOnly) path [| 2uy |]

                equals (System.IO.File.GetUnixFileMode path) ownerOnly
            )

    [<TestCase(null)>]
    [<TestCase("")>]
    [<TestCase("   ")>]
    member _.``a blank path is rejected before a temporary file is opened``(path: string) =
        let mutable opened = false

        let opener (temporary: string) =
            opened <- true
            File.createNew temporary

        %Assert.Catch<ArgumentException>(fun () -> File.writeAtomic opener path [| 1uy |])

        %Assert.Catch<ArgumentException>(fun () ->
            File.writeAtomicAsync opener path CancellationToken.None (ReadOnlyMemory [| 1uy |])
            |> ignore
        )

        isFalse opened

    // 255 is the longest file name: UTF-16 units on Windows, UTF-8 bytes on Linux.
    [<TestCase("a", 255)>]
    [<TestCase("\u00E9", 127)>]
    [<TestCase("\U0001F600", 63)>]
    member _.``a file with the longest legal name can be replaced``(unit: string, count: int) =
        withDirectory (fun dir ->
            let name = String.replicate count unit
            let path = System.IO.Path.Combine(dir, name)
            let mutable temporaryName = ""

            let opener (temporary: string) =
                temporaryName <- System.IO.Path.GetFileName temporary
                File.createNew temporary

            File.writeAtomic opener path [| 1uy |]
            File.writeAtomic opener path [| 2uy |]

            equals (System.IO.File.ReadAllBytes path) [| 2uy |]
            equals (files dir) [| name |]
            isTrue (temporaryName.StartsWith(unit, StringComparison.Ordinal))
            isTrue (temporaryName.Contains ".tmp.")
        )

    [<Test>]
    member _.``writeAtomicWith replaces the file when the writer returns Ok``() =
        withDirectory (fun dir ->
            let path = System.IO.Path.Combine(dir, "state")
            System.IO.File.WriteAllBytes(path, [| 7uy |])
            let mutable seenWhileWriting = [||]

            let result: Result<int, string> =
                (File.writeAtomicWith
                    File.createNew
                    path
                    CancellationToken.None
                    (fun file ct ->
                        task {
                            do! file.WriteAsync(ReadOnlyMemory [| 1uy; 2uy |], ct)
                            seenWhileWriting <- System.IO.File.ReadAllBytes path
                            return Ok 2
                        }
                    ))
                    .GetAwaiter()
                    .GetResult()

            isOk 2 result
            equals seenWhileWriting [| 7uy |]
            equals (System.IO.File.ReadAllBytes path) [| 1uy; 2uy |]
            equals (files dir) [| "state" |]
        )

    [<Test>]
    member _.``writeAtomicWith keeps the old file when the writer returns Error``() =
        withDirectory (fun dir ->
            let path = System.IO.Path.Combine(dir, "state")
            System.IO.File.WriteAllBytes(path, [| 7uy |])
            use body = new MemoryStream([| 1uy; 2uy; 3uy |])

            let result =
                (File.writeAtomicWith
                    File.createNew
                    path
                    CancellationToken.None
                    (fun file ct -> Stream.copyUpTo 2L file ct body))
                    .GetAwaiter()
                    .GetResult()

            isTrue (Result.isError result)
            equals (System.IO.File.ReadAllBytes path) [| 7uy |]
            equals (files dir) [| "state" |]
        )

    [<Test>]
    member _.``writeAtomicWith keeps the old file when the writer throws or is canceled``() =
        withDirectory (fun dir ->
            let path = System.IO.Path.Combine(dir, "state")
            System.IO.File.WriteAllBytes(path, [| 7uy |])
            use cts = new CancellationTokenSource()

            let run (write: unit -> unit) =
                File.writeAtomicWith
                    File.createNew
                    path
                    cts.Token
                    (fun file _ ->
                        task {
                            file.WriteByte 1uy
                            write ()
                            return Ok()
                        }
                    )
                : Threading.Tasks.Task<Result<unit, string>>

            %Assert.ThrowsAsync<InvalidDataException>(fun () -> run (fun () -> raise (InvalidDataException())))

            // Canceled by the time the writer is done: nothing is committed even though it returned Ok.
            let canceled = run (fun () -> cts.Cancel())
            %Assert.CatchAsync<OperationCanceledException>(fun () -> canceled)

            equals (System.IO.File.ReadAllBytes path) [| 7uy |]
            equals (files dir) [| "state" |]
        )

    [<Test>]
    member _.``writeAtomicWith opens nothing when already canceled``() =
        let mutable opened = false

        let opener (temporary: string) =
            opened <- true
            File.createNew temporary

        let canceled: Threading.Tasks.Task<Result<unit, string>> =
            File.writeAtomicWith
                opener
                "never"
                (CancellationToken true)
                (fun _ _ -> Threading.Tasks.Task.FromResult(Ok()))

        %Assert.CatchAsync<OperationCanceledException>(fun () -> canceled)
        isFalse opened

    [<Test>]
    member _.``a move refused while the destination is open succeeds once the holder lets go``() =
        if not (OperatingSystem.IsWindows()) then
            Assert.Ignore "Windows file sharing"

        withDirectory (fun dir ->
            let path = System.IO.Path.Combine(dir, "state")
            System.IO.File.WriteAllBytes(path, [| 7uy |])
            System.IO.File.WriteAllBytes(path + ".new", [| 1uy |])
            use holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
            let mutable pauses = 0

            File.moveOver
                (fun _ ->
                    pauses <- pauses + 1
                    holder.Dispose()
                )
                (path + ".new")
                path

            equals pauses 1
            equals (System.IO.File.ReadAllBytes path) [| 1uy |]

            System.IO.File.WriteAllBytes(path + ".new", [| 2uy |])
            use again = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)

            (File.moveOverAsync
                (fun _ ->
                    again.Dispose()
                    Threading.Tasks.Task.CompletedTask
                )
                (path + ".new")
                path)
                .GetAwaiter()
                .GetResult()

            equals (System.IO.File.ReadAllBytes path) [| 2uy |]
        )

    [<Test>]
    member _.``a destination that stays open keeps its old content and leaves no temporary file``() =
        if not (OperatingSystem.IsWindows()) then
            Assert.Ignore "Windows file sharing"

        withDirectory (fun dir ->
            let path = System.IO.Path.Combine(dir, "state")
            System.IO.File.WriteAllBytes(path, [| 7uy |])

            do
                use _holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)

                %Assert.Catch<UnauthorizedAccessException>(fun () -> File.writeAtomic File.createNew path [| 1uy |])

            equals (System.IO.File.ReadAllBytes path) [| 7uy |]
            equals (files dir) [| "state" |]
        )

    [<Test>]
    member _.``a temporary path that already exists is not deleted``() =
        withDirectory (fun dir ->
            let foreign = System.IO.Path.Combine(dir, "foreign")
            System.IO.File.WriteAllBytes(foreign, [| 5uy |])
            let path = System.IO.Path.Combine(dir, "state")

            %Assert.Throws<IOException>(fun () -> File.writeAtomic (fun _ -> File.createNew foreign) path [| 1uy |])

            equals (files dir) [| "foreign" |]
        )

#else
[<TestFixture>]
type AssetTests() =

    [<Test>]
    member _.``these tests run against the netstandard2.1 asset``() =
        let attribute =
            typeof<TemporaryFileStream>.Assembly
                .GetCustomAttributes(typeof<Runtime.Versioning.TargetFrameworkAttribute>, false)
            |> Array.exactlyOne
            :?> Runtime.Versioning.TargetFrameworkAttribute

        equals attribute.FrameworkName ".NETStandard,Version=v2.1"
#endif

[<TestFixture>]
type FileDeleteTests() =

    [<Test>]
    member _.``delete removes an existing file and returns Ok``() =
        // ARRANGE
        let dir, cleanup = Disposable.tempDir ()

        try
            let path = System.IO.Path.Combine(dir, "victim.txt")
            System.IO.File.WriteAllText(path, "data")

            // ACT
            let result = File.delete path

            // ASSERT
            isOk () result
            isFalse (System.IO.File.Exists path)
        finally
            cleanup.Dispose()

    [<Test>]
    member _.``delete on a missing file is a no-op and returns Ok``() =
        // ARRANGE
        let dir, cleanup = Disposable.tempDir ()

        try
            let path = System.IO.Path.Combine(dir, "never-existed.txt")

            // ACT
            let result = File.delete path

            // ASSERT
            isOk () result
        finally
            cleanup.Dispose()

    [<Test>]
    member _.``delete with a null path returns Error wrapping ArgumentNullException``() =
        // ACT
        let result = File.delete null

        // ASSERT
        match result with
        | Error e -> isTrue (e :? ArgumentNullException)
        | Ok() -> Assert.Fail("expected Error")

    [<Test>]
    member _.``delete with an empty path returns Error wrapping ArgumentException``() =
        // ACT
        let result = File.delete ""

        // ASSERT
        match result with
        | Error e -> isTrue (e :? ArgumentException)
        | Ok() -> Assert.Fail("expected Error")

    [<Test>]
    member _.``deleteIgnore swallows errors from an invalid path without throwing``() =
        // ACT
        File.deleteIgnore null

        // ASSERT
        Assert.Pass()

    [<Test>]
    member _.``deleteIgnore removes an existing file``() =
        // ARRANGE
        let dir, cleanup = Disposable.tempDir ()

        try
            let path = System.IO.Path.Combine(dir, "victim.txt")
            System.IO.File.WriteAllText(path, "data")

            // ACT
            File.deleteIgnore path

            // ASSERT
            isFalse (System.IO.File.Exists path)
        finally
            cleanup.Dispose()

[<TestFixture>]
type FileNotExistsTests() =

    [<Test>]
    member _.``notExists is true for a missing file``() =
        // ARRANGE
        let dir, cleanup = Disposable.tempDir ()

        try
            let path = System.IO.Path.Combine(dir, "missing.txt")

            // ACT / ASSERT
            isTrue (File.notExists path)
        finally
            cleanup.Dispose()

    [<Test>]
    member _.``notExists is false for an existing file``() =
        // ARRANGE
        let dir, cleanup = Disposable.tempDir ()

        try
            let path = System.IO.Path.Combine(dir, "present.txt")
            System.IO.File.WriteAllText(path, "data")

            // ACT / ASSERT
            isFalse (File.notExists path)
        finally
            cleanup.Dispose()

    [<Test>]
    member _.``notExists is true for a null path``() =
        // ACT / ASSERT
        isTrue (File.notExists null)

[<TestFixture>]
type DirectoryTests() =

    [<Test>]
    member _.``notExists is true for a missing directory``() =
        // ARRANGE
        let dir, cleanup = Disposable.tempDir ()

        try
            let path = System.IO.Path.Combine(dir, "missing-subdir")

            // ACT / ASSERT
            isTrue (Directory.notExists path)
        finally
            cleanup.Dispose()

    [<Test>]
    member _.``notExists is false for an existing directory``() =
        // ARRANGE
        let dir, cleanup = Disposable.tempDir ()

        try
            // ACT / ASSERT
            isFalse (Directory.notExists dir)
        finally
            cleanup.Dispose()

    [<Test>]
    member _.``create makes a new directory``() =
        // ARRANGE
        let dir, cleanup = Disposable.tempDir ()

        try
            let path = System.IO.Path.Combine(dir, "child")

            // ACT
            Directory.create path

            // ASSERT
            isTrue (System.IO.Directory.Exists path)
        finally
            cleanup.Dispose()

    [<Test>]
    member _.``create makes all missing parent directories``() =
        // ARRANGE
        let dir, cleanup = Disposable.tempDir ()

        try
            let path = System.IO.Path.Combine(dir, "a", "b", "c")

            // ACT
            Directory.create path

            // ASSERT
            isTrue (System.IO.Directory.Exists path)
        finally
            cleanup.Dispose()

    [<Test>]
    member _.``create on an already-existing directory does not throw``() =
        // ARRANGE
        let dir, cleanup = Disposable.tempDir ()

        try
            // ACT
            Directory.create dir

            // ASSERT
            Assert.Pass()
        finally
            cleanup.Dispose()

    [<Test>]
    member _.``create with a null path propagates ArgumentNullException raw, unlike File.delete``() =
        // ACT / ASSERT
        %Assert.Throws<ArgumentNullException>(fun () -> Directory.create null)

[<TestFixture>]
type PathRandomFileNameTests() =

    [<Test>]
    member _.``getRandomFileName produces a 32-character lowercase hex string``() =
        // ACT
        let name = Path.getRandomFileName ()

        // ASSERT
        equals name.Length 32
        isTrue (name |> Seq.forall (fun c -> (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))

    [<Test>]
    member _.``getRandomFileName produces distinct values across calls``() =
        // ACT
        let a = Path.getRandomFileName ()
        let b = Path.getRandomFileName ()

        // ASSERT
        notEquals a b

    [<Test>]
    member _.``RandomFileName static property produces a 32-character lowercase hex string``() =
        // ACT
        let name = Path.RandomFileName

        // ASSERT
        equals name.Length 32
        isTrue (name |> Seq.forall (fun c -> (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))

    [<Test>]
    member _.``RandomFileName produces a distinct value on each read``() =
        // ACT
        let a = Path.RandomFileName
        let b = Path.RandomFileName

        // ASSERT
        notEquals a b
