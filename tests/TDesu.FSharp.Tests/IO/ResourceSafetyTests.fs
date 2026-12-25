namespace TDesu.FSharp.Tests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open NUnit.Framework
open TDesu.FSharp
open TDesu.FSharp.Operators
open TDesu.FSharp.IO
open TDesu.FSharp.Tasks

/// A body whose length is unknown, delivered in small pieces.
type private ForwardOnlyStream(payload: byte[]) =
    inherit MemoryStream(payload)

    override _.CanSeek = false

    override _.ReadAsync(buffer: Memory<byte>, ct: CancellationToken) =
        base.ReadAsync(buffer.Slice(0, min buffer.Length 4096), ct)

/// A source whose Length is far from the number of bytes it delivers.
type private MisreportingStream(payload: byte[], length: int64) =
    inherit MemoryStream(payload)

    override _.Length = length

/// A disposable that records how many times it was disposed, and optionally throws.
type private Spy(name: string, throwOnDispose: bool) =
    let mutable count = 0
    member _.Name = name
    member _.DisposeCount = count

    interface IDisposable with
        member _.Dispose() =
            count <- count + 1

            if throwOnDispose then
                raise (InvalidOperationException($"dispose failed: {name}"))

[<TestFixture>]
type DisposableCombineTests() =

    [<Test>]
    member _.``a throwing disposable does not stop the others from being disposed``() =
        // ARRANGE
        let first = new Spy("first", throwOnDispose = true)
        let second = new Spy("second", throwOnDispose = false)
        let third = new Spy("third", throwOnDispose = false)
        let combined = Disposable.combine [ first; second; third ]

        // ACT
        %Assert.Throws<InvalidOperationException>(fun () -> combined.Dispose())

        // ASSERT
        equals first.DisposeCount 1
        equals second.DisposeCount 1
        equals third.DisposeCount 1

    [<Test>]
    member _.``two throwing disposables surface as an AggregateException``() =
        // ARRANGE
        let first = new Spy("first", throwOnDispose = true)
        let second = new Spy("second", throwOnDispose = true)
        let combined = Disposable.combine [ first; second ]

        // ACT
        let ex = Assert.Throws<AggregateException>(fun () -> combined.Dispose())

        // ASSERT
        equals ex.InnerExceptions.Count 2
        equals first.DisposeCount 1
        equals second.DisposeCount 1

    [<Test>]
    member _.``an empty list disposes without throwing``() =
        // ARRANGE
        let combined = Disposable.combine []

        // ACT
        combined.Dispose()

        // ASSERT
        Assert.Pass()

    [<Test>]
    member _.``null entries in the list are skipped``() =
        // ARRANGE
        let real = new Spy("real", throwOnDispose = false)
        let combined = Disposable.combine [ null; real; null ]

        // ACT
        combined.Dispose()

        // ASSERT
        equals real.DisposeCount 1

    [<Test>]
    member _.``a null list is treated as empty``() =
        // ARRANGE
        let nullList = Unchecked.defaultof<IDisposable list>
        let combined = Disposable.combine nullList

        // ACT
        combined.Dispose()

        // ASSERT
        Assert.Pass()

    [<Test>]
    member _.``disposing twice disposes each child exactly once``() =
        // ARRANGE
        let child = new Spy("child", throwOnDispose = false)
        let combined = Disposable.combine [ child ]

        // ACT
        combined.Dispose()
        combined.Dispose()

        // ASSERT
        equals child.DisposeCount 1

    [<Test>]
    member _.``two throwing disposables surface in occurrence order, not reversed``() =
        // ARRANGE: combine disposes in reverse, so "second" throws first (chronologically), "first" throws second.
        let first = Disposable.create (fun () -> failwith "first")
        let second = Disposable.create (fun () -> failwith "second")
        let combined = Disposable.combine [ first; second ]

        // ACT
        let ex = Assert.Throws<AggregateException>(fun () -> combined.Dispose())

        // ASSERT
        equals (ex.InnerExceptions |> Seq.map (fun e -> e.Message) |> Seq.toArray) [| "second"; "first" |]

type private CountingStream(payload: byte[]) =
    inherit MemoryStream(payload)
    let mutable disposeCount = 0
    member _.DisposeCount = disposeCount

    override _.Dispose(disposing) =
        disposeCount <- disposeCount + 1
        base.Dispose(disposing)

[<TestFixture>]
type StreamCopyUpToTests() =

    [<Test>]
    member _.``a payload exactly at the cap is copied successfully``() =
        // ARRANGE
        let payload = Array.create 100 1uy
        use source = new MemoryStream(payload)
        use destination = new MemoryStream()

        // ACT
        let result =
            source
            |> Stream.copyUpTo 100L destination CancellationToken.None
            |> Task.getResult

        // ASSERT
        match result with
        | Ok written -> equals written 100L
        | Error e -> Assert.Fail($"expected Ok, got Error {e}")

    [<Test>]
    member _.``a payload one byte over the cap is rejected``() =
        // ARRANGE
        let payload = Array.create 101 1uy
        use source = new MemoryStream(payload)
        use destination = new MemoryStream()

        // ACT
        let result =
            source
            |> Stream.copyUpTo 100L destination CancellationToken.None
            |> Task.getResult

        // ASSERT
        match result with
        | Ok written -> Assert.Fail($"expected Error, got Ok {written}")
        | Error e -> equals e.MaxBytes 100L

    [<Test>]
    member _.``a zero cap rejects any non-empty payload``() =
        // ARRANGE
        use source = new MemoryStream([| 1uy |])
        use destination = new MemoryStream()

        // ACT
        let result =
            source
            |> Stream.copyUpTo 0L destination CancellationToken.None
            |> Task.getResult

        // ASSERT
        isTrue (
            match result with
            | Error _ -> true
            | Ok _ -> false
        )

    [<Test>]
    member _.``an empty source succeeds with zero bytes written``() =
        // ARRANGE
        use source = new MemoryStream([||])
        use destination = new MemoryStream()

        // ACT
        let result =
            source
            |> Stream.copyUpTo 100L destination CancellationToken.None
            |> Task.getResult

        // ASSERT
        match result with
        | Ok written -> equals written 0L
        | Error e -> Assert.Fail($"expected Ok, got Error {e}")

    [<Test>]
    member _.``a null source throws ArgumentNullException, not NullReferenceException``() =
        // ARRANGE
        use destination = new MemoryStream()

        // ACT
        let act () =
            (null: Stream)
            |> Stream.copyUpTo 100L destination CancellationToken.None
            |> ignore

        // ASSERT
        %Assert.Throws<ArgumentNullException>(fun () -> act ())

    [<Test>]
    member _.``a null destination throws ArgumentNullException, not NullReferenceException``() =
        // ARRANGE
        use source = new MemoryStream([| 1uy |])

        // ACT
        let act () =
            source |> Stream.copyUpTo 100L (null: Stream) CancellationToken.None |> ignore

        // ASSERT
        %Assert.Throws<ArgumentNullException>(fun () -> act ())

    [<Test>]
    member _.``cancellation surfaces and leaves the caller's streams open``() =
        // ARRANGE
        let payload = Array.create 1_000_000 1uy
        use source = new CountingStream(payload)
        use destination = new MemoryStream()
        use cts = new CancellationTokenSource()
        cts.Cancel()

        // ACT
        let act () =
            source
            |> Stream.copyUpTo 10_000_000L destination cts.Token
            |> Task.getResult
            |> ignore

        // ASSERT
        %Assert.Throws<TaskCanceledException>(fun () -> act ())
        equals source.DisposeCount 0

    [<Test>]
    member _.``the caller's streams are never disposed by a successful copy``() =
        // ARRANGE
        use source = new CountingStream(Array.create 10 1uy)
        use destination = new MemoryStream()

        // ACT
        let result =
            source
            |> Stream.copyUpTo 100L destination CancellationToken.None
            |> Task.getResult

        // ASSERT
        isTrue (
            match result with
            | Ok _ -> true
            | Error _ -> false
        )

        equals source.DisposeCount 0

    [<Test>]
    member _.``a small cap does not drain a large non-seekable-like source past the cap``() =
        // ARRANGE
        let payload = Array.zeroCreate<byte> (1024 * 1024)
        use source = new MemoryStream(payload)
        use destination = new MemoryStream()

        // ACT
        let result =
            source
            |> Stream.copyUpTo 10L destination CancellationToken.None
            |> Task.getResult

        // ASSERT: the read window is bounded to maxBytes - written + 1, not the whole rented buffer
        // (which ArrayPool may size well above the 81920 bytes requested).
        match result with
        | Error e ->
            equals e.MaxBytes 10L
            equals e.BytesWritten 0L
        | Ok written -> Assert.Fail($"expected Error, got Ok {written}")

        equals source.Position 11L

    [<Test>]
    member _.``readUpTo returns exactly the bytes up to and including the limit``() =
        // ARRANGE: larger than the copy buffer, so it takes several reads
        let payload = Array.init 200_000 byte
        use forwardOnly = new ForwardOnlyStream(payload)
        use seekable = new MemoryStream(payload)
        seekable.Position <- 5L

        // ACT / ASSERT
        isOk payload (Stream.readUpTo 200_000L CancellationToken.None forwardOnly |> Task.getResult)
        isOk payload[5..] (Stream.readUpTo 199_995L CancellationToken.None seekable |> Task.getResult)

    [<Test>]
    member _.``readUpTo rejects a source one byte over the limit, seekable or not``() =
        // ARRANGE
        use forwardOnly = new ForwardOnlyStream(Array.zeroCreate 11)
        use seekable = new MemoryStream(Array.zeroCreate<byte> 11)

        // ACT / ASSERT
        isError (Stream.readUpTo 10L CancellationToken.None forwardOnly |> Task.getResult)
        isError (Stream.readUpTo 10L CancellationToken.None seekable |> Task.getResult)
        equals seekable.Position 0L

    [<Test>]
    member _.``readUpTo of an empty source is an empty array and a cancelled token cancels``() =
        // ARRANGE
        use empty = new ForwardOnlyStream([||])
        use pending = new ForwardOnlyStream([| 1uy |])

        // ACT / ASSERT
        isOk Array.empty<byte> (Stream.readUpTo 0L CancellationToken.None empty |> Task.getResult)

        %Assert.CatchAsync<OperationCanceledException>(fun () ->
            Stream.readUpTo 10L (CancellationToken true) pending :> Task
        )

    [<Test>]
    member _.``readUpTo does not allocate what an overstated Length claims``() =
        use source = new MisreportingStream([| 1uy; 2uy |], 1_000_000_000L)
        let before = GC.GetAllocatedBytesForCurrentThread()

        let result =
            Stream.readUpTo Int64.MaxValue CancellationToken.None source |> Task.getResult

        isTrue (GC.GetAllocatedBytesForCurrentThread() - before < 10_000_000L)
        isOk [| 1uy; 2uy |] result

    [<Test>]
    member _.``readUpTo answers a source longer than an array can be with the typed error``() =
        use source = new MisreportingStream([||], 3_000_000_000L)

        match Stream.readUpTo Int64.MaxValue CancellationToken.None source |> Task.getResult with
        | Ok _ -> Assert.Fail "expected Error"
        | Error exceeded -> equals exceeded.MaxBytes 2147483591L

    [<Test>]
    member _.``a negative maxBytes is rejected instead of silently reporting Ok without reading anything``() =
        // ARRANGE
        let payload = Array.create 10 1uy
        use source = new MemoryStream(payload)
        use destination = new MemoryStream()

        // ACT / ASSERT
        %Assert.Throws<ArgumentOutOfRangeException>(fun () ->
            source
            |> Stream.copyUpTo -1L destination CancellationToken.None
            |> Task.getResult
            |> ignore
        )
