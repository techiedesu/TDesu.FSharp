namespace TDesu.FSharp.Resilience

open System
open System.Threading
open System.Threading.Tasks

/// <summary>
/// Timeout combinators — enforce deadlines on async operations.
/// </summary>
[<RequireQualifiedAccess>]
module Timeout =
    let private exceeded (duration: TimeSpan) (cancellation: OperationCanceledException) : 'a =
        raise (TimeoutException($"Operation exceeded %g{duration.TotalMilliseconds}ms", cancellation))

    /// <summary>
    /// Runs <paramref name="work"/> with a deadline, enforced cooperatively. <paramref name="work"/>
    /// is handed a token cancelled once <paramref name="duration"/> elapses, and
    /// <see cref="TimeoutException"/> is thrown once <paramref name="work"/>'s task completes after
    /// observing that cancellation.
    /// </summary>
    /// <remarks>
    /// The deadline is not forcibly enforced: work that never checks the token, or that keeps running
    /// after the token is cancelled, keeps running to completion, and its result (or exception) is
    /// returned as-is — nothing here aborts it. This is deliberate: there is no safe way to abandon
    /// in-flight work without either orphaning it or racing its own cleanup.
    /// </remarks>
    /// <exception cref="System.TimeoutException">When <paramref name="work"/>'s task ends with a cancellation after the deadline has passed.</exception>
    /// <param name="duration">Maximum time allowed before the operation is cancelled.</param>
    /// <param name="work">Async work that receives a cancellation token linked to the deadline.</param>
    let after (duration: TimeSpan) (work: CancellationToken -> Task<'T>) : Task<'T> =
        task {
            use cts = new CancellationTokenSource(duration)

            try
                return! work cts.Token
            // Judged by the deadline, not by the exception's token: work usually observes it through a
            // token of its own, linked to this one.
            with :? OperationCanceledException as oce when cts.IsCancellationRequested ->
                return exceeded duration oce
        }

    /// <summary>
    /// Runs <paramref name="work"/> with a deadline linked to a parent cancellation token, enforced
    /// cooperatively — see <see cref="after"/> for what that means.
    /// </summary>
    /// <remarks>
    /// <para>
    /// What happened first decides. A cancellation is reported as <see cref="TimeoutException"/> when the
    /// deadline passed before <paramref name="parentCt"/> was canceled, if it was at all. If the parent was
    /// canceled first, its cancellation propagates, even when the deadline passes while
    /// <paramref name="work"/> is still unwinding.
    /// </para>
    /// <para>
    /// Work usually observes the deadline through a token linked to the one it was given, so the exception's
    /// token cannot tell what caused it; the price is that an unrelated cancellation raised after the deadline
    /// has passed is reported as a timeout too.
    /// </para>
    /// </remarks>
    /// <exception cref="System.TimeoutException">When <paramref name="work"/>'s task ends with a cancellation after the deadline has passed, as above.</exception>
    /// <param name="duration">Maximum time allowed before the operation is cancelled.</param>
    /// <param name="parentCt">Parent token that can also trigger cancellation.</param>
    /// <param name="work">Async work that receives a cancellation token linked to both the deadline and the parent token.</param>
    let afterLinked
        (duration: TimeSpan)
        (parentCt: CancellationToken)
        (work: CancellationToken -> Task<'T>)
        : Task<'T> =
        task {
            use cts = new CancellationTokenSource(duration)
            use linked = CancellationTokenSource.CreateLinkedTokenSource(parentCt, cts.Token)
            let parentFirst = ref false

            // Registered after the linked source, so it runs before the cancellation reaches `work`.
            use _parent =
                parentCt.Register(fun () -> Volatile.Write(&parentFirst.contents, not cts.IsCancellationRequested))

            try
                return! work linked.Token
            with :? OperationCanceledException as oce when
                cts.IsCancellationRequested && not (Volatile.Read &parentFirst.contents) ->
                return exceeded duration oce
        }
