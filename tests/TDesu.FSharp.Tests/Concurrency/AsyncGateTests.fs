namespace TDesu.FSharp.Tests

open System
open System.Collections.Concurrent
open System.IO
open System.Threading
open System.Threading.Tasks
open NUnit.Framework
open TDesu.FSharp.Concurrency
open TDesu.FSharp.Operators

[<AutoOpen>]
module private GateTestHelpers =
    let none = CancellationToken.None

    let finished (t: Task<'T>) =
        t.WaitAsync(TimeSpan.FromSeconds 30.).GetAwaiter().GetResult()

    /// Work that records that it ran.
    let record (ran: ConcurrentQueue<string>) (name: string) () : Task<string> =
        ran.Enqueue name
        Task.FromResult name

    let held () =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    /// A blocked UI thread: nothing posted to it ever runs.
    type StalledContext() =
        inherit SynchronizationContext()
        override _.Post(_, _) = ()

[<TestFixture>]
type AsyncGateTests() =

    [<Test>]
    member _.``turns are taken in call order, one at a time``() =
        let gate = AsyncGate()
        let release = held ()
        let ran = ConcurrentQueue<string>()
        let holder = gate.Run(none, fun () -> release.Task)

        let waiting = [| for name in [ "a"; "b"; "c"; "d"; "e" ] -> gate.Run(none, record ran name) |]

        equals ran.Count 0
        release.SetResult()
        %finished holder
        %finished(Task.WhenAll waiting)

        equals (List.ofSeq ran) [ "a"; "b"; "c"; "d"; "e" ]

    [<Test>]
    member _.``a canceled waiter leaves without running and the others keep their turns``() =
        let gate = AsyncGate()
        let release = held ()
        let ran = ConcurrentQueue<string>()
        use cts = new CancellationTokenSource()
        let holder = gate.Run(none, fun () -> release.Task)
        let first = gate.Run(none, record ran "first")
        let canceled = gate.Run(cts.Token, record ran "canceled")
        let last = gate.Run(none, record ran "last")

        cts.Cancel()
        // It leaves while the gate is still held.
        %Assert.CatchAsync<OperationCanceledException>(fun () -> canceled.WaitAsync(TimeSpan.FromSeconds 30.))
        isTrue canceled.IsCanceled

        release.SetResult()
        %finished holder
        %finished first
        %finished last
        equals (List.ofSeq ran) [ "first"; "last" ]

    [<Test>]
    member _.``a call with a canceled token does not take a free gate``() =
        let gate = AsyncGate()
        let ran = ConcurrentQueue<string>()
        let canceled = gate.Run(CancellationToken true, record ran "canceled")

        %Assert.CatchAsync<OperationCanceledException>(fun () -> canceled)
        equals ran.Count 0
        equals (finished (gate.TryRun(TimeSpan.Zero, none, record ran "next"))) (ValueSome "next")

    [<Test>]
    member _.``TryRun gives up on a held gate and leaves no place in the queue``() =
        let gate = AsyncGate()
        let release = held ()
        let ran = ConcurrentQueue<string>()
        let holder = gate.Run(none, fun () -> release.Task)

        equals (finished (gate.TryRun(TimeSpan.Zero, none, record ran "at once"))) ValueNone
        equals (finished (gate.TryRun(TimeSpan.FromMilliseconds 20., none, record ran "expired"))) ValueNone
        let patient = gate.TryRun(Timeout.InfiniteTimeSpan, none, record ran "patient")

        release.SetResult()
        %finished holder
        equals (finished patient) (ValueSome "patient")
        equals (List.ofSeq ran) [ "patient" ]

    [<Test>]
    member _.``TryRun rejects a wait it cannot time``() =
        let gate = AsyncGate()
        let work () = Task.FromResult 1

        %Assert.Throws<ArgumentOutOfRangeException>(fun () ->
            gate.TryRun(TimeSpan.FromSeconds -1., none, work) |> ignore
        )

        %Assert.Throws<ArgumentOutOfRangeException>(fun () -> gate.TryRun(TimeSpan.MaxValue, none, work) |> ignore)
        equals (finished (gate.Run(none, work))) 1

    [<Test>]
    member _.``a failure reaches its own caller and the gate passes on``() =
        let gate = AsyncGate()
        let release = held ()

        let failing: Task<int> =
            gate.Run(
                none,
                fun () ->
                    task {
                        do! release.Task
                        return raise (InvalidDataException "mine")
                    }
            )

        let next = gate.Run(none, fun () -> Task.FromResult 2)
        release.SetResult()

        %Assert.ThrowsAsync<InvalidDataException>(fun () -> failing)
        equals (finished next) 2

    [<Test>]
    member _.``work does not run on the caller's SynchronizationContext, even a stalled one``() =
        let gate = AsyncGate()
        let release = held ()
        let holder = gate.Run(none, fun () -> release.Task)
        let previous = SynchronizationContext.Current
        SynchronizationContext.SetSynchronizationContext(StalledContext())

        let queued =
            try
                gate.Run(none, fun () -> Task.FromResult(isNull SynchronizationContext.Current))
            finally
                SynchronizationContext.SetSynchronizationContext previous

        release.SetResult()
        %finished holder
        isTrue (finished queued)

    [<Test>]
    member _.``the gate is not reentrant``() =
        let gate = AsyncGate()

        let nested =
            gate.Run(none, fun () -> gate.TryRun(TimeSpan.Zero, none, fun () -> Task.FromResult 1))

        equals (finished nested) ValueNone

[<TestFixture>]
type KeyedGateTests() =

    [<Test>]
    member _.``one key waits its turn while another key runs``() =
        let gates = KeyedGate<int>()
        let release = held ()
        let ran = ConcurrentQueue<string>()
        let holder = gates.Run(1, none, fun () -> release.Task)
        let same = gates.Run(1, none, record ran "same key")
        let again = gates.Run(1, none, record ran "same key again")

        equals (finished (gates.Run(2, none, record ran "other key"))) "other key"
        equals (List.ofSeq ran) [ "other key" ]
        equals gates.Count 1

        release.SetResult()
        %finished holder
        %finished same
        %finished again
        equals (List.ofSeq ran) [ "other key"; "same key"; "same key again" ]

    [<Test>]
    member _.``a key is forgotten once nobody holds or waits for it``() =
        let gates = KeyedGate<string>()
        let release = held ()
        let ran = ConcurrentQueue<string>()
        use cts = new CancellationTokenSource()
        let holder = gates.Run("a", none, fun () -> release.Task)
        let canceled = gates.Run("a", cts.Token, record ran "canceled")
        equals (finished (gates.TryRun("a", TimeSpan.Zero, none, record ran "refused"))) ValueNone

        cts.Cancel()
        %Assert.CatchAsync<OperationCanceledException>(fun () -> canceled.WaitAsync(TimeSpan.FromSeconds 30.))
        equals gates.Count 1

        release.SetResult()
        %finished holder
        equals gates.Count 0

        %Assert.ThrowsAsync<InvalidDataException>(fun () ->
            gates.Run("b", none, fun () -> Task.FromException<int>(InvalidDataException())) :> Task
        )

        equals gates.Count 0

    [<Test>]
    member _.``keys follow the comparer, and null is a key``() =
        let gates = KeyedGate<string>(StringComparer.OrdinalIgnoreCase)
        let release = held ()
        let holder = gates.Run("Key", none, fun () -> release.Task)
        let other = gates.Run(null, none, fun () -> release.Task)
        let ran = ConcurrentQueue<string>()

        equals (finished (gates.TryRun("KEY", TimeSpan.Zero, none, record ran "same"))) ValueNone
        equals (finished (gates.TryRun(null, TimeSpan.Zero, none, record ran "null"))) ValueNone
        equals gates.Count 2

        release.SetResult()
        %finished holder
        %finished other
        equals (finished (KeyedGate<unit>().Run((), none, fun () -> Task.FromResult 1))) 1
