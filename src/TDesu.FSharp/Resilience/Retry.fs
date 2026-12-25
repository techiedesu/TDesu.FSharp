namespace TDesu.FSharp.Resilience

open System
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks
open TDesu.FSharp

/// <summary>
/// Retry combinators with exponential backoff and fixed delay strategies.
/// </summary>
/// <namespacedoc>
///   <summary>Resilience patterns: Retry (exponential backoff), CircuitBreaker, Timeout, Memoize (with TTL), Saga (transactional orchestration).</summary>
/// </namespacedoc>
[<RequireQualifiedAccess>]
module Retry =
    /// Re-raises <paramref name="ex"/> with its original stack trace intact, usable where an
    /// expression of type <c>'a</c> is required (a <c>task</c> exception handler cannot use
    /// F#'s <c>reraise()</c>).
    /// <param name="ex">The exception to re-raise.</param>
    let inline private reraiseCaptured (ex: exn) : 'a =
        ExceptionDispatchInfo.Capture(ex).Throw()
        Unchecked.defaultof<'a>

    /// Wraps a cancellation that happened while the retry loop's own token was not canceled: the
    /// resulting task must fault rather than cancel, so that a caller checking <c>Task.IsCanceled</c>
    /// is not misled into thinking it was.
    /// <param name="oce">The foreign cancellation to wrap.</param>
    let inline private foreignCancellation (oce: OperationCanceledException) : exn =
        InvalidOperationException(
            "The operation was canceled while the token given to the retry loop was not. Not retried, and not reported as the retry loop's own cancellation.",
            oce
        )
        :> exn

    /// <summary>
    /// The maximum delay <see cref="backoffDelay"/> (and so <see cref="withBackoff"/>) will ever wait
    /// between attempts, regardless of how large the exponential computation grows.
    /// </summary>
    let maxBackoffDelay = TimeSpan.FromMinutes 1.

    /// <summary>
    /// The delay before retry number <paramref name="attempt"/> (zero-based): <paramref name="baseDelay"/>
    /// doubled <paramref name="attempt"/> times, capped at <see cref="maxBackoffDelay"/>.
    /// </summary>
    /// <param name="baseDelay">Initial delay; doubles after each failed attempt.</param>
    /// <param name="attempt">The zero-based attempt number that just failed.</param>
    let backoffDelay (baseDelay: TimeSpan) (attempt: int) : TimeSpan =
        // Zero times an overflowed power of two is NaN, which TimeSpan rejects.
        if baseDelay = TimeSpan.Zero then
            TimeSpan.Zero
        else
            let rawMs = baseDelay.TotalMilliseconds * pown 2.0 attempt
            TimeSpan.FromMilliseconds(min rawMs maxBackoffDelay.TotalMilliseconds)

    /// <summary>
    /// Retries <paramref name="f"/> up to <paramref name="maxRetries"/> times with exponential backoff.
    /// Base delay doubles each attempt, capped at <see cref="maxBackoffDelay"/>. Throws the last
    /// exception if all attempts fail.
    /// </summary>
    /// <remarks>
    /// Cancellation is never retried. Once <paramref name="ct"/> is canceled, an
    /// <see cref="System.OperationCanceledException"/> from <paramref name="f"/> — whether it carries
    /// <paramref name="ct"/> or a token linked to it — ends the returned task <c>Canceled</c>. While
    /// <paramref name="ct"/> is not canceled, a cancellation is not retried either, but surfaces as a
    /// <c>Faulted</c> task wrapping the original exception, since reporting <c>Canceled</c> would mislead
    /// a caller that checks it.
    /// </remarks>
    /// <example>
    /// <code>
    /// let! result = Retry.withBackoff 3 (TimeSpan.FromSeconds 1.) (fun () -> httpClient.GetAsync(url))
    /// </code>
    /// </example>
    /// <exception cref="System.ArgumentException">When <paramref name="maxRetries"/> or <paramref name="baseDelay"/> is negative.</exception>
    /// <exception cref="System.Exception">Re-raises the last exception after all retries are exhausted.</exception>
    /// <param name="maxRetries">Maximum number of retry attempts.</param>
    /// <param name="baseDelay">Initial delay; doubles after each failed attempt.</param>
    /// <param name="ct">Cancellation token to abort the retry loop.</param>
    /// <param name="f">Async factory to invoke on each attempt.</param>
    let withBackoff (maxRetries: int) (baseDelay: TimeSpan) (ct: CancellationToken) (f: unit -> Task<'T>) : Task<'T> =
        if maxRetries < 0 then
            invalidArg (nameof maxRetries) $"Must be non-negative, got %d{maxRetries}"

        if baseDelay < TimeSpan.Zero then
            invalidArg (nameof baseDelay) $"Must be non-negative, got %A{baseDelay}"

        task {
            let mutable attempt = 0
            let mutable lastEx: exn = null
            let mutable result = Unchecked.defaultof<'T>
            let mutable success = false
            let mutable stop = false

            while not success && not stop && attempt <= maxRetries do
                ct.ThrowIfCancellationRequested()

                try
                    let! v = f ()
                    result <- v
                    success <- true
                with
                | :? OperationCanceledException as oce ->
                    ct.ThrowIfCancellationRequested()
                    lastEx <- foreignCancellation oce
                    stop <- true
                | ex ->
                    lastEx <- ex

                    if attempt < maxRetries then
                        do!
                            Task.Delay(
                                int (min (backoffDelay baseDelay attempt).TotalMilliseconds (float Int32.MaxValue)),
                                ct
                            )

                    attempt <- attempt + 1

            if not success then
                ExceptionDispatchInfo.Capture(lastEx).Throw()

            return result
        }

    /// <summary>
    /// Retries <paramref name="f"/> with exponential backoff, returning <c>Result</c> instead of throwing.
    /// </summary>
    /// <remarks>
    /// Cancellation of the retry loop's own <paramref name="ct"/> is never turned into an
    /// <c>Error</c>: it propagates, leaving the returned task itself <c>Canceled</c>. Every other
    /// failure — including a cancellation while <paramref name="ct"/> is not canceled, which
    /// <see cref="withBackoff"/> already turns into an ordinary failure — becomes <c>Error</c>.
    /// </remarks>
    /// <returns><c>Ok(value)</c> on success, <c>Error(exn)</c> after all retries fail.</returns>
    /// <param name="maxRetries">Maximum number of retry attempts.</param>
    /// <param name="baseDelay">Initial delay; doubles after each failed attempt.</param>
    /// <param name="ct">Cancellation token to abort the retry loop.</param>
    /// <param name="f">Async factory to invoke on each attempt.</param>
    let tryWithBackoff
        (maxRetries: int)
        (baseDelay: TimeSpan)
        (ct: CancellationToken)
        (f: unit -> Task<'T>)
        : Task<Result<'T, exn>> =
        task {
            try
                let! v = withBackoff maxRetries baseDelay ct f
                return Ok v
            with
            | :? OperationCanceledException as oce when ct.IsCancellationRequested -> return reraiseCaptured oce
            | ex -> return Error ex
        }

    /// <summary>
    /// Retries <paramref name="f"/> with a fixed delay between attempts.
    /// </summary>
    /// <remarks>
    /// Cancellation is handled exactly as in <see cref="withBackoff"/>: never retried, the retry
    /// loop's own cancellation propagates as <c>Canceled</c>, any other surfaces as <c>Faulted</c>.
    /// </remarks>
    /// <exception cref="System.ArgumentException">When <paramref name="maxRetries"/> or <paramref name="delay"/> is negative.</exception>
    /// <exception cref="System.Exception">Re-raises the last exception after all retries are exhausted.</exception>
    /// <param name="maxRetries">Maximum number of retry attempts.</param>
    /// <param name="delay">Fixed delay between each attempt.</param>
    /// <param name="ct">Cancellation token to abort the retry loop.</param>
    /// <param name="f">Async factory to invoke on each attempt.</param>
    let withDelay (maxRetries: int) (delay: TimeSpan) (ct: CancellationToken) (f: unit -> Task<'T>) : Task<'T> =
        if maxRetries < 0 then
            invalidArg (nameof maxRetries) $"Must be non-negative, got %d{maxRetries}"

        if delay < TimeSpan.Zero then
            invalidArg (nameof delay) $"Must be non-negative, got %A{delay}"

        task {
            let mutable attempt = 0
            let mutable lastEx: exn = null
            let mutable result = Unchecked.defaultof<'T>
            let mutable success = false
            let mutable stop = false

            while not success && not stop && attempt <= maxRetries do
                ct.ThrowIfCancellationRequested()

                try
                    let! v = f ()
                    result <- v
                    success <- true
                with
                | :? OperationCanceledException as oce ->
                    ct.ThrowIfCancellationRequested()
                    lastEx <- foreignCancellation oce
                    stop <- true
                | ex ->
                    lastEx <- ex

                    if attempt < maxRetries then
                        do! Task.Delay(delay, ct)

                    attempt <- attempt + 1

            if not success then
                ExceptionDispatchInfo.Capture(lastEx).Throw()

            return result
        }

    /// <summary>
    /// Retries an operation that reports failure as <c>Error</c>, asking <paramref name="next"/> after each one
    /// whether to try again and how long to wait first.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <paramref name="next"/> gets the zero-based number of the attempt that just failed, as
    /// <see cref="backoffDelay"/> takes it, and the error. <c>ValueNone</c> returns that error;
    /// <c>ValueSome delay</c> waits and calls <paramref name="operation"/> again. Attempt limits, permanent
    /// errors and a delay the server asked for are all its decision.
    /// </para>
    /// <para>
    /// A negative delay counts as zero, and one longer than <see cref="System.Int32.MaxValue"/> milliseconds
    /// (24.8 days) is shortened to that. <paramref name="ct"/> cancels the wait and is handed to every call of
    /// <paramref name="operation"/>.
    /// </para>
    /// <para>
    /// Exceptions from <paramref name="operation"/> or <paramref name="next"/> are not retried and propagate as
    /// they are. That includes a cancellation while <paramref name="ct"/> is not canceled, which
    /// <see cref="withBackoff"/> and <see cref="withDelay"/> instead wrap in an
    /// <see cref="System.InvalidOperationException"/> so that their task faults: here the returned task ends
    /// <c>Canceled</c> with the operation's own exception.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// let next attempt error =
    ///     match error with
    ///     | RateLimited serverDelay when attempt &lt; 5 ->
    ///         ValueSome(max (Retry.backoffDelay (TimeSpan.FromSeconds 1.) attempt) serverDelay)
    ///     | _ -> ValueNone
    ///
    /// let! response = Retry.withSchedule next ct (fun ct -> send request ct)
    /// </code>
    /// </example>
    /// <param name="next">Decides after each failure: give up, or wait this long and try again.</param>
    /// <param name="ct">Cancels the loop: checked before every attempt and during every wait.</param>
    /// <param name="operation">One attempt.</param>
    let withSchedule
        (next: int -> 'Error -> TimeSpan voption)
        (ct: CancellationToken)
        (operation: CancellationToken -> Task<Result<'T, 'Error>>)
        : Task<Result<'T, 'Error>> =
        task {
            let mutable attempt = 0
            let mutable outcome = ValueNone

            while outcome.IsNone do
                ct.ThrowIfCancellationRequested()

                match! operation ct with
                | Ok value -> outcome <- ValueSome(Ok value)
                | Error error ->
                    match next attempt error with
                    | ValueNone -> outcome <- ValueSome(Error error)
                    | ValueSome delay ->
                        if delay >= TimeSpan.FromMilliseconds 1. then
                            do! Task.Delay(int (min delay.TotalMilliseconds (float Int32.MaxValue)), ct)
                        else
                            // Task.Delay would complete at once; keep a loop of instant failures off the caller.
                            do! Task.Yield()

                        attempt <- attempt + 1

            return outcome.Value
        }
