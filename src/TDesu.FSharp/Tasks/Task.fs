namespace TDesu.FSharp.Tasks

open System
open System.Threading
open System.Threading.Tasks
open System.Runtime.CompilerServices
open System.Runtime.ExceptionServices
open TDesu.FSharp.Operators

/// <summary>
/// What one step of <see cref="M:TDesu.FSharp.Tasks.Task.loop"/> decided: run again with the next
/// state, or stop and hand back the result.
/// </summary>
/// <namespacedoc>
///   <summary>Task and TaskResult combinators, Task.loop, TaskGroup (structured concurrency), parallelThrottle, fireAndForget.</summary>
/// </namespacedoc>
[<Struct; RequireQualifiedAccess>]
type Loop<'State, 'Result> =
    /// Run the step again with this state.
    | Continue of state: 'State
    /// The loop is over; this is its result.
    | Stop of result: 'Result

/// <summary>
/// Task combinators — map, bind, zip, catch, loop, and more for <see cref="Task{T}"/>.
/// </summary>
/// <remarks>
/// All functions are <c>inline</c> for zero-overhead abstractions. Thread-safe by design.
/// </remarks>
module Task =
    /// Converts a non-generic Task to Task&lt;unit&gt;.
    /// <param name="t">The non-generic task to convert.</param>
    let inline asUnit (t: Task) : Task<unit> = task { do! t }

    /// <summary>
    /// Fire-and-forget: starts a task without awaiting. Logs exceptions via <paramref name="onError"/>.
    /// </summary>
    /// <remarks><paramref name="onError"/> should not throw; if it does, the exception is silently swallowed.</remarks>
    /// <param name="onError">Callback invoked with the exception if the task faults.</param>
    /// <param name="f">Factory that produces the task to run.</param>
    let inline fireAndForget (onError: exn -> unit) (f: unit -> Task) =
        task {
            try
                do! f ()
            with ex ->
                try
                    onError ex
                with _ ->
                    ()
        }
        |> ignore

    /// <summary>
    /// Runs tasks in parallel with a throttle (max concurrent). Returns all results.
    /// </summary>
    /// <remarks>
    /// A null <paramref name="items"/>
    /// sequence is treated as empty (returns an empty array).
    /// The semaphore is guaranteed to outlive every task that can still call <c>Release()</c> on it:
    /// if enumerating <paramref name="items"/> or awaiting the throttle throws (e.g. a cancelled wait
    /// or a throwing enumerator), every already-spawned task is drained before the semaphore is
    /// disposed, so none of them can release an already-disposed <see cref="SemaphoreSlim"/>.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="maxConcurrent"/> is not positive.</exception>
    /// <param name="maxConcurrent">Maximum number of tasks allowed to run concurrently. Must be positive.</param>
    /// <param name="items">The input sequence of items to process. Null is treated as empty.</param>
    /// <param name="ct">Observed before each item is dequeued and while waiting for a throttle slot.</param>
    /// <param name="f">Async function applied to each item.</param>
    let parallelThrottle
        (maxConcurrent: int)
        (items: 'T seq)
        (ct: CancellationToken)
        (f: 'T -> Task<'TResult>)
        : Task<'TResult[]> =
        if maxConcurrent <= 0 then
            invalidArg (nameof maxConcurrent) $"Must be positive, got %d{maxConcurrent}"

        let items = if isNotNullRef items then items else Seq.empty

        task {
            let semaphore = new SemaphoreSlim(maxConcurrent)

            try
                let tasks = ResizeArray<Task<'TResult>>()

                try
                    for item in items do
                        ct.ThrowIfCancellationRequested()
                        do! semaphore.WaitAsync(ct)

                        tasks.Add(
                            task {
                                try
                                    return! f item
                                finally
                                    semaphore.Release() |> ignore
                            }
                        )

                    return! Task.WhenAll(tasks)
                with ex ->
                    // Drain every already-spawned task so its `finally semaphore.Release()` still
                    // targets a live semaphore instead of the one about to be disposed below.
                    if tasks.Count > 0 then
                        try
                            do! Task.WhenAll(tasks) :> Task
                        with _ ->
                            ()

                    ExceptionDispatchInfo.Capture(ex).Throw()
                    return Unchecked.defaultof<_>
            finally
                semaphore.Dispose()
        }

    /// <summary>
    /// Runs tasks in parallel with a throttle, ignoring results.
    /// </summary>
    /// <remarks>
    /// Same null-input and semaphore-lifetime guarantees as <see cref="parallelThrottle"/>: a null
    /// <paramref name="items"/> sequence is treated as empty, and the semaphore is disposed only after
    /// every spawned task has been drained, even if the loop itself throws.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="maxConcurrent"/> is not positive.</exception>
    /// <param name="maxConcurrent">Maximum number of tasks allowed to run concurrently. Must be positive.</param>
    /// <param name="items">The input sequence of items to process. Null is treated as empty.</param>
    /// <param name="ct">Observed before each item is dequeued and while waiting for a throttle slot.</param>
    /// <param name="f">Async function applied to each item.</param>
    let parallelThrottleUnit
        (maxConcurrent: int)
        (items: 'T seq)
        (ct: CancellationToken)
        (f: 'T -> Task<unit>)
        : Task<unit> =
        if maxConcurrent <= 0 then
            invalidArg (nameof maxConcurrent) $"Must be positive, got %d{maxConcurrent}"

        let items = if isNotNullRef items then items else Seq.empty

        task {
            let semaphore = new SemaphoreSlim(maxConcurrent)

            try
                let tasks = ResizeArray<Task<unit>>()

                try
                    for item in items do
                        ct.ThrowIfCancellationRequested()
                        do! semaphore.WaitAsync(ct)

                        tasks.Add(
                            task {
                                try
                                    do! f item
                                finally
                                    semaphore.Release() |> ignore
                            }
                        )

                    let! _ = Task.WhenAll(tasks)
                    ()
                with ex ->
                    if tasks.Count > 0 then
                        try
                            do! Task.WhenAll(tasks) :> Task
                        with _ ->
                            ()

                    ExceptionDispatchInfo.Capture(ex).Throw()
                    return Unchecked.defaultof<_>
            finally
                semaphore.Dispose()

            return ()
        }

    /// <summary>
    /// Blocks until the task completes (ConfigureAwait false). No-op if null; an already-completed
    /// task still has its result observed, so a fault or cancellation that happened before the call
    /// is not silently swallowed.
    /// </summary>
    /// <remarks>
    /// <c>ConfigureAwait(false)</c> here only controls how <i>this call</i> resumes after <paramref name="t"/>
    /// completes — it cannot change how <paramref name="t"/> itself resumes internally. If
    /// <paramref name="t"/>'s own <c>do!</c>/<c>await</c> captured an ambient
    /// <see cref="System.Threading.SynchronizationContext"/> when it started (the default, absent an
    /// explicit <c>ConfigureAwait(false)</c> inside <paramref name="t"/> itself), its continuation can
    /// only run once something posts to and pumps that context — and the one thread that could have
    /// pumped it is the one now blocked here. Safe on a plain thread-pool thread, where
    /// <c>SynchronizationContext.Current</c> is <c>null</c>; calling this from a thread with a
    /// captured context (a UI thread, classic ASP.NET) can deadlock. If in doubt, use
    /// <c>ConfigureAwait(false)</c> throughout the awaited call chain, not just at this call site.
    /// </remarks>
    /// <param name="t">The task to wait on.</param>
    let runSynchronously (t: #Task) =
        if isNotNullRef t then
            t.ConfigureAwait(false).GetAwaiter().GetResult()

    /// <summary>Synchronously gets the result of a Task (ConfigureAwait false).</summary>
    /// <remarks>Same captured-<see cref="System.Threading.SynchronizationContext"/> deadlock risk as
    /// <see cref="runSynchronously"/> — see its remarks.</remarks>
    /// <param name="t">The task whose result to retrieve.</param>
    let inline getResult (t: Task<_>) =
        t.ConfigureAwait(false).GetAwaiter().GetResult()

    /// Maps the result of a task with the given function.
    /// <param name="f">The mapping function.</param>
    /// <param name="t">The input task.</param>
    let inline map ([<InlineIfLambda>] f: 'T -> 'TResult) (t: Task<'T>) : Task<'TResult> =
        // Most awaited work in a request pipeline is already finished by the time it is mapped
        // (a cache hit, a buffered read), and driving the state machine for it costs ~3x what
        // reading the result does. The builder reports a throwing `f` as a faulted task and an
        // OperationCanceledException as a cancelled one carrying the original exception instance,
        // never as a synchronous throw — this path uses the same builder so it answers exactly the
        // same way.
        if t.IsCompletedSuccessfully then
            try
                Task.FromResult(f t.Result)
            with ex ->
                let mutable b = AsyncTaskMethodBuilder<'TResult>()
                b.SetException ex
                b.Task
        else
            task {
                let! v = t
                return f v
            }

    /// Chains a task-returning function on the result of a task.
    /// <param name="f">The binding function returning a new task.</param>
    /// <param name="t">The input task.</param>
    let inline bind ([<InlineIfLambda>] f: 'T -> Task<'TResult>) (t: Task<'T>) : Task<'TResult> =
        // Same completed-input shortcut as `map`, with the same fault/cancel contract.
        if t.IsCompletedSuccessfully then
            try
                f t.Result
            with ex ->
                let mutable b = AsyncTaskMethodBuilder<'TResult>()
                b.SetException ex
                b.Task
        else
            task {
                let! v = t
                return! f v
            }

    /// Wraps a value in a completed task.
    /// <param name="v">The value to wrap.</param>
    let inline singleton (v: 'T) : Task<'T> = Task.FromResult(v)

    /// Discards the task result, returning Task&lt;unit&gt;.
    /// <param name="t">The task whose result to discard.</param>
    let inline ignore (t: Task<_>) : Task<unit> =
        if t.IsCompletedSuccessfully then
            Task.FromResult()
        else
            task {
                let! _ = t
                return ()
            }

    /// Combines two tasks into a tuple, running them concurrently.
    /// <param name="t1">The first task.</param>
    /// <param name="t2">The second task.</param>
    let inline zip (t1: Task<'T1>) (t2: Task<'T2>) : Task<'T1 * 'T2> =
        task {
            let! a = t1
            and! b = t2
            return (a, b)
        }

    /// Combines three tasks into a triple, running them concurrently.
    /// <param name="t1">The first task.</param>
    /// <param name="t2">The second task.</param>
    /// <param name="t3">The third task.</param>
    let inline zip3 (t1: Task<'T1>) (t2: Task<'T2>) (t3: Task<'T3>) : Task<'T1 * 'T2 * 'T3> =
        task {
            let! a = t1
            and! b = t2
            and! c = t3
            return (a, b, c)
        }

    /// Maps a function over two task results, running them concurrently.
    /// <param name="f">The mapping function taking two values.</param>
    /// <param name="t1">The first task.</param>
    /// <param name="t2">The second task.</param>
    let inline map2 ([<InlineIfLambda>] f: 'T1 -> 'T2 -> 'TResult) (t1: Task<'T1>) (t2: Task<'T2>) : Task<'TResult> =
        task {
            let! a = t1
            and! b = t2
            return f a b
        }

    /// <summary>
    /// Runs a task inside a try/catch, returning <c>Ok</c> on success or <c>Error(exn)</c> on failure.
    /// </summary>
    /// <param name="t">The task to execute inside a try/catch.</param>
    let inline catch (t: Task<'T>) : Task<Result<'T, exn>> =
        task {
            try
                let! v = t
                return Ok v
            with e ->
                return Error e
        }

    /// <summary>
    /// Polls a condition with short delays until it returns true or timeout is reached.
    /// Returns true if condition was met, false on timeout.
    /// </summary>
    /// <param name="timeout">Maximum duration to wait.</param>
    /// <param name="condition">Predicate polled until it returns true.</param>
    let waitUntil (timeout: TimeSpan) (condition: unit -> bool) : Task<bool> =
        task {
            let sw = System.Diagnostics.Stopwatch.StartNew()
            let mutable met = condition ()

            while not met && sw.Elapsed < timeout do
                do! Task.Delay 10
                met <- condition ()

            return met
        }

    /// <summary>
    /// Runs <paramref name="step"/> again and again, threading a state through, until it answers
    /// <see cref="Loop{TState,TResult}.Stop"/>. This is how to write a recursive <c>task { }</c>
    /// without recursion: a loop whose body is an ordinary task-returning function.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>return! step next</c> inside a <c>task { }</c> is not a tail call. The builder awaits the
    /// inner task, so every activation stays registered as the continuation of the one after it:
    /// a loop written that way keeps one state machine per iteration alive until it ends
    /// (measured on a socket read loop: 568 bytes per iteration, released only when the
    /// connection dropped) and, when the awaited operations complete synchronously, nests real
    /// stack frames — a 1 MB thread-pool stack overflowed between 1,000 and 1,500 iterations.
    /// </para>
    /// <para>
    /// Here each <paramref name="step"/> call is its own task, awaited from one <c>while</c>, so
    /// the loop runs in constant heap and constant stack however long it lives. Exceptions from a
    /// step end the loop and fault the returned task; cancellation is the step's business — make it
    /// answer <c>Stop</c> or throw.
    /// </para>
    /// </remarks>
    /// <param name="step">One iteration: takes the current state and decides whether to continue with a new one or stop with the result.</param>
    /// <param name="state">The state handed to the first step.</param>
    /// <example>
    /// <code>
    /// let receiveLoop (transport: ITransport) =
    ///     Task.loop (fun () -> task {
    ///         match! transport.ReceiveAsync ct with
    ///         | Ok frame -> handle frame; return Loop.Continue ()
    ///         | Error e -> return Loop.Stop e
    ///     }) ()
    /// </code>
    /// </example>
    let loop (step: 'State -> Task<Loop<'State, 'Result>>) (state: 'State) : Task<'Result> =
        task {
            let mutable current = state
            let mutable result = ValueNone

            while result.IsNone do
                match! step current with
                | Loop.Continue next -> current <- next
                | Loop.Stop r -> result <- ValueSome r

            return result.Value
        }
