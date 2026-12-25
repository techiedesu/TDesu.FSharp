namespace TDesu.FSharp.Tasks

open System
open System.Threading.Tasks

/// <summary>
/// Structured concurrency: run multiple tasks, cancel all on first failure.
/// Similar to Go's <c>errgroup</c>.
/// </summary>
/// <example>
/// <code>
/// use group = new TaskGroup()
/// let mutable user = Unchecked.defaultof&lt;_&gt;
/// let mutable orders = Unchecked.defaultof&lt;_&gt;
/// group.Run(fun ct -> task { let! u = fetchUser ct in user &lt;- u })
/// group.Run(fun ct -> task { let! o = fetchOrders ct in orders &lt;- o })
/// do! group.WaitAll()
/// </code>
/// </example>
[<Sealed>]
type TaskGroup private (cts: System.Threading.CancellationTokenSource, parent: System.Threading.CancellationToken) =
    let tasks = System.Collections.Concurrent.ConcurrentBag<Task>()
    let errors = System.Collections.Concurrent.ConcurrentBag<exn>()
    let token = cts.Token

    /// Creates a TaskGroup with its own CancellationTokenSource.
    new() = new TaskGroup(new System.Threading.CancellationTokenSource(), System.Threading.CancellationToken.None)

    /// Creates a TaskGroup linked to a parent CancellationToken.
    /// <param name="parentToken">Parent token — group cancels when parent does.</param>
    new(parentToken: System.Threading.CancellationToken) =
        new TaskGroup(System.Threading.CancellationTokenSource.CreateLinkedTokenSource(parentToken), parentToken)

    /// Token that is cancelled when any task fails or the group is disposed. Stays readable after
    /// <see cref="M:TDesu.FSharp.Tasks.TaskGroup.Dispose"/>, unlike <c>cts.Token</c> itself.
    member _.Token = token

    /// <summary>
    /// Add a task to the group. On failure, all other tasks are cancelled.
    /// </summary>
    /// <remarks>
    /// Only a cancellation raised through the group's own <see cref="Token"/> is treated as quiet;
    /// one raised through any other token — a foreign deadline, a token the callback closed over
    /// itself — is reported like any other failure, the same attribution
    /// <see cref="M:TDesu.FSharp.Resilience.Retry.withBackoff"/> uses for its own token.
    /// </remarks>
    /// <param name="f">Async function receiving the group's CancellationToken.</param>
    member _.Run(f: System.Threading.CancellationToken -> Task) =
        let t =
            task {
                try
                    do! f token
                with
                | :? OperationCanceledException as oce when oce.CancellationToken = token && cts.IsCancellationRequested ->
                    ()
                | ex ->
                    errors.Add(ex)

                    try
                        cts.Cancel()
                    with :? ObjectDisposedException ->
                        ()
            }

        tasks.Add(t)

    /// <summary>
    /// Wait for all tasks to complete. Throws <see cref="AggregateException"/> if any failed, and
    /// <see cref="OperationCanceledException"/> if the parent token was canceled and nothing failed otherwise.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A canceled parent means the work was abandoned, so <c>WaitAll</c> does not report success even when
    /// every task returned quietly. A task's own failure still comes out as <see cref="AggregateException"/>.
    /// </para>
    /// <para>
    /// Also waits for a task added via <see cref="Run"/> while this call is already awaiting
    /// earlier ones — it re-snapshots the task set after each round and keeps awaiting until a
    /// round adds nothing new, instead of awaiting a single snapshot taken when <c>WaitAll</c> was
    /// first called. This matches the dynamic fan-out a Go <c>errgroup</c> supports (<c>Wait</c>
    /// there is counter-based, not a point-in-time snapshot), which this type's own summary already
    /// compares itself to.
    /// </para>
    /// </remarks>
    member _.WaitAll() : Task =
        task {
            let mutable snapshot = tasks.ToArray()
            let mutable previousCount = -1

            while snapshot.Length <> previousCount do
                previousCount <- snapshot.Length

                try
                    do! Task.WhenAll(snapshot)
                with _ ->
                    ()

                snapshot <- tasks.ToArray()

            let failures = errors.ToArray()

            // With the parent canceled, a task that saw it through a token linked to the group's is no failure.
            if failures |> Array.forall (fun e -> e :? OperationCanceledException) then
                parent.ThrowIfCancellationRequested()

            if failures.Length > 0 then
                raise (AggregateException(failures))
        }

    interface IDisposable with
        member _.Dispose() =
            try
                cts.Cancel()
            with :? ObjectDisposedException ->
                ()

            cts.Dispose()
