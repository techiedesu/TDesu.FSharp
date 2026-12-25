namespace TDesu.FSharp.Concurrency

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

/// Who holds one gate and who waits for it, in arrival order. Not thread-safe: the owner locks.
[<Sealed; AllowNullLiteral>]
type internal Turns() =
    let waiting = LinkedList<TaskCompletionSource<bool>>()
    let mutable held = false

    /// Takes a free gate (true, null), else queues for it (false, node) or, with `queue` off, does neither.
    member _.Enter(queue: bool) : struct (bool * LinkedListNode<TaskCompletionSource<bool>>) =
        if not held then
            held <- true
            struct (true, null)
        elif queue then
            let waiter =
                TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)

            struct (false, waiting.AddLast waiter)
        else
            struct (false, null)

    /// False when the waiter was already given the gate, or has already left.
    member _.Leave(node: LinkedListNode<TaskCompletionSource<bool>>) =
        if isNull node.List then
            false
        else
            waiting.Remove node
            true

    /// Hands the gate to the longest waiter. False when nobody waited, which leaves the gate free.
    member _.Pass() =
        match waiting.First with
        | null ->
            held <- false
            false
        | first ->
            waiting.Remove first
            first.Value.SetResult true
            true

module internal Turn =
    let checkWait (wait: TimeSpan) =
        if
            wait <> Timeout.InfiniteTimeSpan
            && (wait < TimeSpan.Zero || wait.TotalMilliseconds > float Int32.MaxValue)
        then
            raise (ArgumentOutOfRangeException(nameof wait, wait, "Must be zero or more, or Timeout.InfiniteTimeSpan."))

    /// True once the gate is this waiter's, false when `wait` passed first. A waiter that gives up leaves the
    /// queue, so that the gate is never handed to it.
    let private granted
        (sync: obj)
        (turns: Turns)
        (node: LinkedListNode<TaskCompletionSource<bool>>)
        (wait: TimeSpan)
        (ct: CancellationToken)
        : Task<bool> =
        backgroundTask {
            let leave (complete: TaskCompletionSource<bool> -> unit) =
                if lock sync (fun () -> turns.Leave node) then
                    complete node.Value

            use _canceled =
                ct.Register(fun () -> leave (fun waiter -> waiter.TrySetCanceled ct |> ignore))

            use expiry =
                if wait = Timeout.InfiniteTimeSpan then
                    null
                else
                    new CancellationTokenSource(wait)

            use _expired =
                if isNull expiry then
                    Unchecked.defaultof<CancellationTokenRegistration>
                else
                    expiry.Token.Register(fun () -> leave (fun waiter -> waiter.TrySetResult false |> ignore))

            return! node.Value.Task
        }

    /// Runs `work` when the turn entered for it comes. The place in the queue was taken by the caller, before
    /// anything here suspends; `backgroundTask` keeps all of it off the caller's SynchronizationContext.
    let run
        (sync: obj)
        (turns: Turns)
        (taken: bool)
        (node: LinkedListNode<TaskCompletionSource<bool>>)
        (wait: TimeSpan)
        (ct: CancellationToken)
        (release: unit -> unit)
        (work: unit -> Task<'T>)
        : Task<'T voption> =
        backgroundTask {
            let! mine =
                if taken then Task.FromResult true
                elif isNull node then Task.FromResult false
                else granted sync turns node wait ct

            if not mine then
                return ValueNone
            else
                try
                    ct.ThrowIfCancellationRequested()
                    let! value = work ()
                    return ValueSome value
                finally
                    release ()
        }

/// <summary>
/// An asynchronous lock: one piece of work at a time, in the order the calls were made.
/// </summary>
/// <remarks>
/// <para>
/// The place in the queue is taken on the calling thread, so calls made one after another run one after another,
/// which <see cref="System.Threading.SemaphoreSlim"/> does not promise. The work never runs on the caller's
/// <see cref="System.Threading.SynchronizationContext"/>, so a caller that blocks a UI thread on the result does
/// not deadlock the gate.
/// </para>
/// <para>
/// The cancellation token and the wait limit end the wait for a turn, not work that has started: a caller that
/// gives up leaves the queue without running and without affecting the others. An exception from the work reaches
/// its own caller only, and the gate passes on. There is nothing to dispose.
/// </para>
/// <para>
/// Not reentrant: work that calls back into the same gate and awaits it waits for itself for ever.
/// </para>
/// <para>
/// The work returns <c>Task&lt;'T&gt;</c>; a second overload for <c>Task</c> would make every lambda ambiguous.
/// Pass a plain task through <c>Task.asUnit</c>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// let writes = AsyncGate()
/// let save state = writes.Run(ct, fun () -> store.Write state)
/// let flush () = writes.Run(ct, fun () -> stream.FlushAsync ct |> Task.asUnit)
/// </code>
/// </example>
[<Sealed>]
type AsyncGate() =
    let sync = obj ()
    let turns = Turns()

    let release () =
        lock sync (fun () -> turns.Pass() |> ignore)

    member private _.Enter(wait: TimeSpan, ct: CancellationToken, work: unit -> Task<'T>) : Task<'T voption> =
        if ct.IsCancellationRequested then
            Task.FromCanceled<'T voption> ct
        else
            let struct (taken, node) = lock sync (fun () -> turns.Enter(wait <> TimeSpan.Zero))
            Turn.run sync turns taken node wait ct release work

    /// <summary>Runs <paramref name="work"/> when every earlier call has had its turn.</summary>
    /// <param name="ct">Ends the wait for a turn.</param>
    /// <param name="work">What to run while holding the gate.</param>
    member this.Run(ct: CancellationToken, work: unit -> Task<'T>) : Task<'T> =
        let turn = this.Enter(Timeout.InfiniteTimeSpan, ct, work)

        backgroundTask {
            let! outcome = turn
            return outcome.Value
        }

    /// <summary>
    /// <see cref="Run"/>, giving up with <c>ValueNone</c> when the turn has not come within
    /// <paramref name="wait"/>. <c>TimeSpan.Zero</c> runs the work only if the gate is free.
    /// </summary>
    /// <exception cref="System.ArgumentOutOfRangeException">When <paramref name="wait"/> is negative (other than
    /// <c>Timeout.InfiniteTimeSpan</c>) or longer than <c>Int32.MaxValue</c> milliseconds.</exception>
    /// <param name="wait">The longest time to wait for a turn.</param>
    /// <param name="ct">Ends the wait for a turn.</param>
    /// <param name="work">What to run while holding the gate.</param>
    member this.TryRun(wait: TimeSpan, ct: CancellationToken, work: unit -> Task<'T>) : Task<'T voption> =
        Turn.checkWait wait
        this.Enter(wait, ct, work)

/// <summary>
/// One <see cref="AsyncGate"/> per key: work for the same key runs one at a time in call order, work for
/// different keys does not wait for each other.
/// </summary>
/// <remarks>
/// A key takes memory only while somebody holds or waits for its gate. Ordering, cancellation, failures and
/// non-reentrancy are those of <see cref="AsyncGate"/>, and so is the shape of the work: pass a plain
/// <c>Task</c> through <c>Task.asUnit</c>.
/// </remarks>
/// <example>
/// <code>
/// let chats = KeyedGate&lt;int64&gt;()
/// let update chatId = chats.Run(chatId, ct, fun () -> readModifyWrite chatId)
/// let drop chatId = chats.Run(chatId, ct, fun () -> connection.DeleteAsync(chatId, ct) |> Task.asUnit)
/// </code>
/// </example>
[<Sealed>]
type KeyedGate<'Key when 'Key: equality>(comparer: IEqualityComparer<'Key>) =
    let sync = obj ()

    let gates = Dictionary<ValueTuple<'Key>, Turns>(NullableKeyComparer<'Key> comparer)

    new() = KeyedGate<'Key>(EqualityComparer<'Key>.Default)

    member private _.Enter
        (key: 'Key, wait: TimeSpan, ct: CancellationToken, work: unit -> Task<'T>)
        : Task<'T voption> =
        if ct.IsCancellationRequested then
            Task.FromCanceled<'T voption> ct
        else
            let slot = ValueTuple<'Key>(key)

            let struct (turns, taken, node) =
                lock
                    sync
                    (fun () ->
                        let turns =
                            match gates.TryGetValue slot with
                            | true, existing -> existing
                            | _ ->
                                let added = Turns()
                                gates[slot] <- added
                                added

                        let struct (taken, node) = turns.Enter(wait <> TimeSpan.Zero)
                        struct (turns, taken, node)
                    )

            let release () =
                lock
                    sync
                    (fun () ->
                        if not (turns.Pass()) then
                            gates.Remove slot |> ignore
                    )

            Turn.run sync turns taken node wait ct release work

    /// <summary>Runs <paramref name="work"/> when every earlier call for <paramref name="key"/> has had its turn.</summary>
    /// <param name="key">Which gate to take.</param>
    /// <param name="ct">Ends the wait for a turn.</param>
    /// <param name="work">What to run while holding the key's gate.</param>
    member this.Run(key: 'Key, ct: CancellationToken, work: unit -> Task<'T>) : Task<'T> =
        let turn = this.Enter(key, Timeout.InfiniteTimeSpan, ct, work)

        backgroundTask {
            let! outcome = turn
            return outcome.Value
        }

    /// <summary>
    /// <see cref="Run"/>, giving up with <c>ValueNone</c> when the turn has not come within
    /// <paramref name="wait"/>. <c>TimeSpan.Zero</c> runs the work only if the key is free.
    /// </summary>
    /// <exception cref="System.ArgumentOutOfRangeException">When <paramref name="wait"/> is negative (other than
    /// <c>Timeout.InfiniteTimeSpan</c>) or longer than <c>Int32.MaxValue</c> milliseconds.</exception>
    /// <param name="key">Which gate to take.</param>
    /// <param name="wait">The longest time to wait for a turn.</param>
    /// <param name="ct">Ends the wait for a turn.</param>
    /// <param name="work">What to run while holding the key's gate.</param>
    member this.TryRun(key: 'Key, wait: TimeSpan, ct: CancellationToken, work: unit -> Task<'T>) : Task<'T voption> =
        Turn.checkWait wait
        this.Enter(key, wait, ct, work)

    /// How many keys are held or waited for.
    member _.Count: int = lock sync (fun () -> gates.Count)
