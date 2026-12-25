namespace TDesu.FSharp.Tests

open System
open System.Buffers
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Threading
open System.Threading.Tasks
open NUnit.Framework
open TDesu.FSharp
open TDesu.FSharp.ActivePatterns
open TDesu.FSharp.Buffers
open TDesu.FSharp.Concurrency
open TDesu.FSharp.Hashing
open TDesu.FSharp.IO
open TDesu.FSharp.Operators
open TDesu.FSharp.Resilience
open TDesu.FSharp.Tasks

[<AutoOpen>]
module private Release310Helpers =
    /// Runs what is posted to it on the pool, with itself current, the way a UI dispatcher runs it on its thread.
    type MarkingContext() =
        inherit SynchronizationContext()

        override this.Post(callback, state) =
            ThreadPool.QueueUserWorkItem(fun _ ->
                SynchronizationContext.SetSynchronizationContext this

                try
                    callback.Invoke state
                finally
                    SynchronizationContext.SetSynchronizationContext null
            )
            |> ignore

    let underContext (context: SynchronizationContext) (action: unit -> 'T) =
        let previous = SynchronizationContext.Current
        SynchronizationContext.SetSynchronizationContext context

        try
            action ()
        finally
            SynchronizationContext.SetSynchronizationContext previous

    let await (t: Task<'T>) =
        t.WaitAsync(TimeSpan.FromSeconds 30.).GetAwaiter().GetResult()

    /// What starting a loop did: whether the call came back at all, and what it threw.
    let startOnOwnThread (start: CancellationToken -> Task) =
        use cts = new CancellationTokenSource()
        let mutable failure: exn = null

        let thread =
            Thread(
                (fun () ->
                    try
                        start cts.Token |> ignore
                    with ex ->
                        failure <- ex
                ),
                IsBackground = true
            )

        thread.Start()
        let returned = thread.Join(TimeSpan.FromSeconds 5.)
        cts.Cancel()
        returned, failure

    /// Work that cancels `caller` and then observes that through a token of its own.
    let cancelledThroughLinkedToken (caller: CancellationTokenSource) () : Task<int> =
        task {
            use linked = CancellationTokenSource.CreateLinkedTokenSource caller.Token
            caller.Cancel()
            linked.Token.ThrowIfCancellationRequested()
            return 1
        }

    let waitsOnLinkedToken (ct: CancellationToken) : Task<int> =
        task {
            use linked = CancellationTokenSource.CreateLinkedTokenSource ct
            do! Task.Delay(Timeout.Infinite, linked.Token)
            return 1
        }

type private InternalUnion =
    | InternalFirst
    | InternalSecond of int

type PrivateRepresentation =
    private
    | RepresentationFirst
    | RepresentationSecond

    static member Second = RepresentationSecond

[<Struct>]
type private InternalStructUnion =
    | StructFirst
    | StructSecond

[<TestFixture>]
type MemoizeFailureTests() =

    let failingOnce (failOn: int) =
        let mutable calls = 0

        let f (_: string) =
            calls <- calls + 1

            if calls = failOn then
                raise (InvalidDataException "transient")

            calls

        f

    [<Test>]
    member _.``create asks again after a failure``() =
        let cached = Memoize.create (failingOnce 1)
        %Assert.Throws<InvalidDataException>(fun () -> cached "k" |> ignore)

        equals (cached "k") 2
        equals (cached "k") 2

    [<Test>]
    member _.``withTtl asks again after a failed first computation``() =
        let cached = Memoize.withTtl (TimeSpan.FromHours 1.) (failingOnce 1)
        %Assert.Throws<InvalidDataException>(fun () -> cached "k" |> ignore)

        equals (cached "k") 2

    [<Test>]
    member _.``withTtl asks again after a failed refresh``() =
        let cached = Memoize.withTtl TimeSpan.Zero (failingOnce 2)
        equals (cached "k") 1
        %Assert.Throws<InvalidDataException>(fun () -> cached "k" |> ignore)

        equals (cached "k") 3

[<TestFixture>]
type NullKeyTests() =

    [<Test>]
    member _.``unit and None are keys like any other``() =
        equals (Memoize.create (fun () -> 1) ()) 1
        equals (Memoize.create (fun (k: int option) -> defaultArg k 7) None) 7
        equals (Memoize.withTtl (TimeSpan.FromHours 1.) (fun () -> 2) ()) 2
        equals (await (Memoize.createAsync (fun () -> Task.FromResult 3) ())) 3
        equals (await (Memoize.withTtlAsync (TimeSpan.FromHours 1.) (fun () -> Task.FromResult 4) ())) 4

    [<Test>]
    member _.``SingleFlight runs for a unit key and for a null key with a custom comparer``() =
        equals (await (SingleFlight<unit, int>().Run((), fun () -> Task.FromResult 1))) 1

        let flights = SingleFlight<string, int>(StringComparer.OrdinalIgnoreCase)
        equals (await (flights.Run(null, fun () -> Task.FromResult 2))) 2
        isFalse (flights.IsRunning null)

[<TestFixture>]
type TemporaryFilePermissionTests() =

    [<Test>]
    member _.``a default temporary file is readable by its owner only``() =
        if OperatingSystem.IsWindows() then
            Assert.Ignore "Unix permissions"
        else
            use stream = new TemporaryFileStream()

            equals (System.IO.File.GetUnixFileMode stream.FileName) (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)

[<TestFixture>]
type LinkedCancellationTests() =

    let assertCanceled (running: Task<'T>) =
        %Assert.CatchAsync<OperationCanceledException>(fun () -> running :> Task)
        isTrue running.IsCanceled

    [<Test>]
    member _.``withBackoff reports the caller's cancellation seen through a linked token``() =
        use cts = new CancellationTokenSource()

        Retry.withBackoff 3 TimeSpan.Zero cts.Token (cancelledThroughLinkedToken cts)
        |> assertCanceled

    [<Test>]
    member _.``tryWithBackoff does not turn the caller's cancellation into Error``() =
        use cts = new CancellationTokenSource()

        Retry.tryWithBackoff 3 TimeSpan.Zero cts.Token (cancelledThroughLinkedToken cts)
        |> assertCanceled

    [<Test>]
    member _.``withDelay reports the caller's cancellation seen through a linked token``() =
        use cts = new CancellationTokenSource()

        Retry.withDelay 3 TimeSpan.Zero cts.Token (cancelledThroughLinkedToken cts)
        |> assertCanceled

    [<Test>]
    member _.``after reports a timeout seen through a linked token``() =
        %Assert.ThrowsAsync<TimeoutException>(fun () ->
            Timeout.after (TimeSpan.FromMilliseconds 20.) waitsOnLinkedToken :> Task
        )

    [<Test>]
    member _.``afterLinked reports a timeout seen through a linked token``() =
        %Assert.ThrowsAsync<TimeoutException>(fun () ->
            Timeout.afterLinked (TimeSpan.FromMilliseconds 20.) CancellationToken.None waitsOnLinkedToken :> Task
        )

    [<Test>]
    member _.``a parent canceled before the deadline is not reported as a timeout``() =
        use parent = new CancellationTokenSource()

        // Unwinding outlasts the deadline.
        let work (ct: CancellationToken) : Task<int> =
            task {
                parent.Cancel()
                do! Task.Delay 600
                ct.ThrowIfCancellationRequested()
                return 1
            }

        %Assert.CatchAsync<OperationCanceledException>(fun () ->
            Timeout.afterLinked (TimeSpan.FromMilliseconds 200.) parent.Token work :> Task
        )

    [<Test>]
    member _.``PostAsync cancelled by its caller carries the caller's token``() =
        let release = TaskCompletionSource()
        use cts = new CancellationTokenSource()

        let worker =
            ChannelWorker.startBounded 1 (fun (_: int) -> release.Task) ignore CancellationToken.None

        try
            // One item in the handler and one in the queue: the third waits for room.
            worker.PostAsync(1, CancellationToken.None).GetAwaiter().GetResult()
            worker.PostAsync(2, CancellationToken.None).GetAwaiter().GetResult()
            let blocked = worker.PostAsync(3, cts.Token)
            cts.Cancel()

            let error = Assert.CatchAsync<OperationCanceledException>(fun () -> blocked)

            equals error.CancellationToken cts.Token
        finally
            release.SetResult()
            worker.Complete()

    [<Test>]
    member _.``backoffDelay of a zero base delay stays zero for any attempt``() =
        equals (Retry.backoffDelay TimeSpan.Zero 1100) TimeSpan.Zero

[<TestFixture>]
type TaskGroupParentCancellationTests() =

    [<Test>]
    member _.``WaitAll is canceled when the parent was canceled``() =
        use parent = new CancellationTokenSource()
        use group = new TaskGroup(parent.Token)
        group.Run(fun ct -> Task.Delay(Timeout.Infinite, ct))
        parent.Cancel()

        let waiting = group.WaitAll()

        %Assert.CatchAsync<OperationCanceledException>(fun () -> waiting)
        isTrue waiting.IsCanceled

    [<Test>]
    member _.``WaitAll is canceled when a child saw the parent's cancellation through a linked token``() =
        use parent = new CancellationTokenSource()
        use group = new TaskGroup(parent.Token)
        group.Run(fun ct -> waitsOnLinkedToken ct :> Task)
        parent.Cancel()

        let waiting = group.WaitAll()

        %Assert.CatchAsync<OperationCanceledException>(fun () -> waiting)
        isTrue waiting.IsCanceled

    [<Test>]
    member _.``a child failure is still reported when the parent was canceled too``() =
        use parent = new CancellationTokenSource()
        use group = new TaskGroup(parent.Token)
        group.Run(fun _ -> Task.FromException(InvalidDataException "broken"))
        parent.Cancel()

        let error = Assert.ThrowsAsync<AggregateException>(fun () -> group.WaitAll())

        isTrue (error.InnerExceptions |> Seq.exists (fun e -> e :? InvalidDataException))

[<TestFixture>]
type PeriodicTimerIntervalTests() =

    let completedAction () = Task.FromResult()
    let halfMillisecond = TimeSpan.FromTicks 5000L
    let tooLong = TimeSpan.FromDays 60.

    let assertReturns (start: CancellationToken -> Task) =
        let returned, failure = startOnOwnThread start
        isTrue returned
        isTrue (isNull failure)

    let assertRejected (start: CancellationToken -> Task) =
        let returned, failure = startOnOwnThread start
        isTrue returned
        isTrue (failure :? ArgumentException)

    [<Test>]
    member _.``a sub-millisecond interval does not keep the caller``() =
        assertReturns (fun ct -> PeriodicTimer.start halfMillisecond completedAction ct ignore)
        assertReturns (fun ct -> PeriodicTimer.startCounted halfMillisecond (fun _ -> Task.FromResult()) ct ignore)
        assertReturns (fun ct -> PeriodicTimer.startImmediate halfMillisecond completedAction ct ignore)

        assertReturns (fun ct ->
            PeriodicTimer.run (fun () -> Task.FromResult halfMillisecond) ct (fun _ -> TimeSpan.Zero)
        )

    [<Test>]
    member _.``an interval no timer can hold is rejected``() =
        assertRejected (fun ct -> PeriodicTimer.start tooLong completedAction ct ignore)
        assertRejected (fun ct -> PeriodicTimer.startCounted tooLong (fun _ -> Task.FromResult()) ct ignore)
        assertRejected (fun ct -> PeriodicTimer.startImmediate tooLong completedAction ct ignore)

    [<Test>]
    member _.``run waits out a pause no timer can hold instead of faulting``() =
        task {
            use cts = new CancellationTokenSource()

            let loop =
                PeriodicTimer.run (fun () -> Task.FromResult tooLong) cts.Token (fun _ -> TimeSpan.Zero)

            isFalse loop.IsFaulted
            cts.Cancel()
            do! loop.WaitAsync(TimeSpan.FromSeconds 30.)
        }

[<TestFixture>]
type WorkerContextTests() =

    /// The context the first handled item saw.
    let observed (run: (unit -> unit) -> unit) =
        let seen =
            TaskCompletionSource<SynchronizationContext>(TaskCreationOptions.RunContinuationsAsynchronously)

        let context = MarkingContext()
        underContext context (fun () -> run (fun () -> seen.TrySetResult SynchronizationContext.Current |> ignore))
        await seen.Task

    [<Test>]
    member _.``ChannelWorker handlers do not run on the caller's SynchronizationContext``() =
        use cts = new CancellationTokenSource()

        let seen =
            observed (fun record ->
                let worker =
                    ChannelWorker.start
                        (fun (_: int) ->
                            record ()
                            Task.CompletedTask
                        )
                        ignore
                        cts.Token

                worker.Post 1
            )

        cts.Cancel()
        isTrue (isNull seen)

    [<Test>]
    member _.``bounded ChannelWorker handlers do not run on the caller's SynchronizationContext``() =
        use cts = new CancellationTokenSource()

        let seen =
            observed (fun record ->
                let worker =
                    ChannelWorker.startBounded
                        1
                        (fun (_: int) ->
                            record ()
                            Task.CompletedTask
                        )
                        ignore
                        cts.Token

                isTrue (worker.TryPost 1)
            )

        cts.Cancel()
        isTrue (isNull seen)

    [<Test>]
    member _.``timer actions do not run on the caller's SynchronizationContext``() =
        use cts = new CancellationTokenSource()

        let seen =
            observed (fun record ->
                PeriodicTimer.startImmediate
                    (TimeSpan.FromHours 1.)
                    (fun () ->
                        record ()
                        Task.FromResult()
                    )
                    cts.Token
                    ignore
                |> ignore
            )

        cts.Cancel()
        isTrue (isNull seen)

[<TestFixture>]
type CircuitBreakerStateTests() =

    let succeed (breaker: CircuitBreaker.Breaker) =
        await (breaker.Run(fun () -> Task.FromResult 1))

    let failWith (breaker: CircuitBreaker.Breaker) (error: exn) =
        %Assert.CatchAsync(fun () -> breaker.Run(fun () -> Task.FromException<int> error) :> Task)

    [<Test>]
    member _.``a slow call that succeeds during the probe does not let other callers in``() =
        let breaker =
            CircuitBreaker.create {
                Threshold = 2
                Cooldown = TimeSpan.Zero
            }

        let slow = TaskCompletionSource<int>()
        let probe = TaskCompletionSource<int>()
        failWith breaker (InvalidDataException())
        let first = breaker.Run(fun () -> slow.Task)
        failWith breaker (InvalidDataException())
        let probing = breaker.Run(fun () -> probe.Task)

        slow.SetResult 1
        %await first

        %Assert.ThrowsAsync<InvalidOperationException>(fun () -> breaker.Run(fun () -> Task.FromResult 2) :> Task)

        probe.SetResult 3
        equals (await probing) 3

    [<Test>]
    member _.``a dependency cut off by its own deadline opens the circuit``() =
        let breaker =
            CircuitBreaker.create {
                Threshold = 2
                Cooldown = TimeSpan.FromHours 1.
            }

        use caller = new CancellationTokenSource()

        let hung () : Task<int> =
            task {
                use deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds 1.)
                do! Task.Delay(Timeout.Infinite, deadline.Token)
                return 1
            }

        %Assert.CatchAsync<OperationCanceledException>(fun () -> breaker.Run(hung) :> Task)
        %Assert.CatchAsync<OperationCanceledException>(fun () -> breaker.Run(caller.Token, hung) :> Task)

        %Assert.ThrowsAsync<InvalidOperationException>(fun () -> breaker.Run(fun () -> Task.FromResult 2) :> Task)

    [<Test>]
    member _.``calls the caller abandoned do not open the circuit``() =
        let breaker =
            CircuitBreaker.create {
                Threshold = 1
                Cooldown = TimeSpan.FromHours 1.
            }

        use caller = new CancellationTokenSource()
        caller.Cancel()

        %Assert.CatchAsync<OperationCanceledException>(fun () ->
            breaker.Run(caller.Token, fun () -> Task.FromCanceled<int> caller.Token) :> Task
        )

        equals (succeed breaker) 1

    [<Test>]
    member _.``an abandoned probe leaves the next call free to probe``() =
        let breaker =
            CircuitBreaker.create {
                Threshold = 1
                Cooldown = TimeSpan.FromMilliseconds 200.
            }

        failWith breaker (InvalidDataException())
        Thread.Sleep 400
        use caller = new CancellationTokenSource()
        caller.Cancel()

        %Assert.CatchAsync<OperationCanceledException>(fun () ->
            breaker.Run(caller.Token, fun () -> Task.FromCanceled<int> caller.Token) :> Task
        )

        equals (succeed breaker) 1

    [<Test>]
    member _.``the longest cooldown keeps the circuit open``() =
        let breaker =
            CircuitBreaker.create {
                Threshold = 1
                Cooldown = TimeSpan.MaxValue
            }

        failWith breaker (InvalidDataException())

        %Assert.ThrowsAsync<InvalidOperationException>(fun () -> breaker.Run(fun () -> Task.FromResult 2) :> Task)

[<TestFixture>]
type RateLimiterClockStepTests() =

    [<Test>]
    member _.``a clock that steps back cannot hold the limiter past one window``() =
        let start = DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero)
        let clock = FakeClock(start)
        let window = TimeSpan.FromSeconds 1.
        let limiter = SlidingWindowLimiter(1, window, clock)
        isOk () (limiter.TryAcquire())

        clock.Set(start.AddHours -1.)

        equals (limiter.TryAcquire()) (Error window)
        clock.Advance window
        isOk () (limiter.TryAcquire())

[<TestFixture>]
type GuardNaNTests() =

    [<Test>]
    member _.``NaN is neither positive, nor non-negative, nor in a range``() =
        %Assert.Catch<ArgumentException>(fun () -> Guard.positive "v" nan)
        %Assert.Catch<ArgumentException>(fun () -> Guard.notNegative "v" nan)
        %Assert.Catch<ArgumentException>(fun () -> Guard.inRange "v" 0.0 1.0 nan)
        %Assert.Catch<ArgumentException>(fun () -> Guard.positive "v" Single.NaN)

[<TestFixture>]
type ListComparerTests() =

    [<Test>]
    member _.``forList agrees with its hash for arrays as elements``() =
        let comparer = CollectionComparer.forList<int[]> ()
        let shared = [| 1 |]

        isTrue (comparer.Equals([ shared ], [ shared ]))
        isFalse (comparer.Equals([ [| 1 |] ], [ [| 1 |] ]))

    [<Test>]
    member _.``forList finds a list holding NaN``() =
        let keys = Dictionary<float list, int>(CollectionComparer.forList<float> ())
        keys[[ nan ]] <- 1

        isTrue (keys.ContainsKey [ nan ])

[<TestFixture>]
type IntegerPatternCultureTests() =

    [<Test>]
    member _.``Int and Int64 read a minus sign whatever the ambient culture``() =
        let culture = CultureInfo.InvariantCulture.Clone() :?> CultureInfo
        culture.NumberFormat.NegativeSign <- "~"
        let previous = CultureInfo.CurrentCulture
        CultureInfo.CurrentCulture <- culture

        try
            match "-42" with
            | Parse.Int n -> equals n -42
            | _ -> Assert.Fail "Int did not match"

            match "-42" with
            | Parse.Int64 n -> equals n -42L
            | _ -> Assert.Fail "Int64 did not match"
        finally
            CultureInfo.CurrentCulture <- previous

[<TestFixture>]
type NonPublicUnionTests() =

    [<Test>]
    member _.``internal unions are unions``() =
        equals (Union.caseName (InternalSecond 1)) "InternalSecond"
        equals (Union.caseNames<InternalUnion> ()) [| "InternalFirst"; "InternalSecond" |]

    [<Test>]
    member _.``unions with a private representation are unions``() =
        equals (Union.caseName PrivateRepresentation.Second) "RepresentationSecond"

    [<Test>]
    member _.``internal struct unions are unions``() =
        equals (Union.caseName StructSecond) "StructSecond"
        equals (Union.caseNames<InternalStructUnion> ()) [| "StructFirst"; "StructSecond" |]

[<TestFixture>]
type SmallFixTests() =

    // Named in the stack trace, so an optimized build must not inline it.
    [<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
    static member private FailingCleanup() : unit = raise (InvalidDataException "cleanup")

    [<Test>]
    member _.``regionEquals rejects a negative length``() =
        %Assert.Throws<ArgumentOutOfRangeException>(fun () -> Bytes.regionEquals [| 1uy |] 0 [| 2uy |] 0 -1 |> ignore)

    [<Test>]
    member _.``disposal keeps the stack trace of the only failure``() =
        let stack = Disposable.deferStack ()
        stack.Add SmallFixTests.FailingCleanup

        let fromStack =
            Assert.Throws<InvalidDataException>(fun () -> (stack :> IDisposable).Dispose())

        let combined = Disposable.combine [ Disposable.create SmallFixTests.FailingCleanup ]
        let fromCombine = Assert.Throws<InvalidDataException>(fun () -> combined.Dispose())

        isTrue (fromStack.StackTrace.Contains "FailingCleanup")
        isTrue (fromCombine.StackTrace.Contains "FailingCleanup")

    [<Test>]
    member _.``copyUpTo clears the pooled buffer it used``() =
        use source = new MemoryStream(Array.create 4096 0xABuy)
        use destination = new MemoryStream()

        // Everything completes synchronously, so the pool hands this thread the buffer just returned.
        isOk 4096L (source |> Stream.copyUpTo 8192L destination CancellationToken.None |> await)
        let reused = ArrayPool<byte>.Shared.Rent 81920

        try
            isTrue (reused |> Array.forall ((=) 0uy))
        finally
            ArrayPool<byte>.Shared.Return reused
