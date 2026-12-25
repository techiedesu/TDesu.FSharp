namespace TDesu.FSharp.Concurrency

open System
open System.Threading.Tasks

/// <summary>
/// Periodic background timer — runs an action at fixed intervals with cancellation.
/// </summary>
/// <remarks>
/// The loops never run on the caller's <see cref="System.Threading.SynchronizationContext"/>: started from a UI
/// thread, the action runs on the thread pool and has to post to the UI itself.
/// </remarks>
[<RequireQualifiedAccess>]
module PeriodicTimer =
    // Task.Delay truncates anything shorter to zero and completes at once, and rejects anything longer.
    let private shortestDelay = TimeSpan.FromMilliseconds 1.
    let private longestDelay = TimeSpan.FromMilliseconds 4294967294.

    let private rejectTooLong (interval: TimeSpan) =
        if interval > longestDelay then
            invalidArg (nameof interval) $"Must be at most %A{longestDelay}, got %A{interval}"

    /// Starts a background loop that runs action every interval.
    /// <exception cref="System.ArgumentException">When <paramref name="interval"/> is negative or longer than
    /// 4294967294 milliseconds (49.7 days).</exception>
    /// <param name="interval">The delay between each tick. Below one millisecond the loop runs as fast as the
    /// scheduler allows (via Task.Yield instead of Task.Delay); negative is rejected.</param>
    /// <param name="action">The async action to execute on each tick.</param>
    /// <param name="ct">The cancellation token to stop the loop.</param>
    /// <param name="onError">Handler invoked when the action throws a non-cancellation exception.</param>
    let start
        (interval: TimeSpan)
        (action: unit -> Task<unit>)
        (ct: Threading.CancellationToken)
        (onError: exn -> unit)
        =
        if interval.Ticks < 0L then
            invalidArg (nameof interval) $"Must not be negative, got %A{interval}"

        rejectTooLong interval

        let t =
            backgroundTask {
                while not ct.IsCancellationRequested do
                    try
                        if interval >= shortestDelay then
                            do! Task.Delay(interval, ct)
                        else
                            do! Task.Yield()

                        do! action ()
                    with
                    | :? OperationCanceledException when ct.IsCancellationRequested -> ()
                    | ex ->
                        try
                            onError ex
                        with _ ->
                            ()
            }

        t :> Task

    /// Like start, but action receives a counter (0-based) for each attempt — advanced whether
    /// or not the attempt throws, so it never repeats an index.
    /// <exception cref="System.ArgumentException">When <paramref name="interval"/> is negative or longer than
    /// 4294967294 milliseconds (49.7 days).</exception>
    /// <param name="interval">The delay between each tick. Below one millisecond the loop runs as fast as the
    /// scheduler allows (via Task.Yield instead of Task.Delay); negative is rejected.</param>
    /// <param name="action">The async action to execute, receiving the current tick index.</param>
    /// <param name="ct">The cancellation token to stop the loop.</param>
    /// <param name="onError">Handler invoked when the action throws a non-cancellation exception.</param>
    let startCounted
        (interval: TimeSpan)
        (action: int -> Task<unit>)
        (ct: Threading.CancellationToken)
        (onError: exn -> unit)
        =
        if interval.Ticks < 0L then
            invalidArg (nameof interval) $"Must not be negative, got %A{interval}"

        rejectTooLong interval

        let mutable tick = 0

        let t =
            backgroundTask {
                while not ct.IsCancellationRequested do
                    try
                        if interval >= shortestDelay then
                            do! Task.Delay(interval, ct)
                        else
                            do! Task.Yield()

                        let current = tick
                        tick <- tick + 1
                        do! action current
                    with
                    | :? OperationCanceledException when ct.IsCancellationRequested -> ()
                    | ex ->
                        try
                            onError ex
                        with _ ->
                            ()
            }

        t :> Task

    /// Runs action at once, then again interval after each run ends, until ct fires.
    /// A run that throws is reported to onError and the next run still happens. Only a
    /// cancellation that is ct's own ends the loop quietly; an OperationCanceledException
    /// raised for any other reason — an inner deadline, a foreign token — is a failure like
    /// any other, so it is reported and waited out rather than spun on.
    /// <exception cref="System.ArgumentException">When <paramref name="interval"/> is longer than
    /// 4294967294 milliseconds (49.7 days).</exception>
    /// <param name="interval">The delay after each run ends, before the next one starts. Below one millisecond
    /// the next run starts as soon as the scheduler allows.</param>
    /// <param name="action">The async action to execute on each run.</param>
    /// <param name="ct">The cancellation token to stop the loop.</param>
    /// <param name="onError">Handler invoked when a run throws. The next run still happens.</param>
    let startImmediate
        (interval: TimeSpan)
        (action: unit -> Task<unit>)
        (ct: Threading.CancellationToken)
        (onError: exn -> unit)
        : Task =
        rejectTooLong interval

        let t =
            backgroundTask {
                while not ct.IsCancellationRequested do
                    try
                        do! action ()
                    with
                    | :? OperationCanceledException when ct.IsCancellationRequested -> ()
                    | ex ->
                        try
                            onError ex
                        with _ ->
                            ()

                    if interval >= shortestDelay then
                        try
                            do! Task.Delay(interval, ct)
                        with :? OperationCanceledException ->
                            ()
                    else
                        do! Task.Yield()
            }

        t :> Task

    /// Runs step at once and again after the pause it answers with, until ct fires.
    /// A step that throws is reported to onError, whose answer is the pause before the next
    /// attempt. Only a cancellation that is ct's own ends the loop quietly; an
    /// OperationCanceledException raised for any other reason — an inner deadline, a foreign
    /// token — goes to onError like any other failure, so a step that keeps being cancelled
    /// is paused between attempts rather than spun on. The loop always suspends at least once
    /// per iteration — including when the answered pause is zero, or onError itself throws —
    /// instead of hijacking the caller's thread. A pause longer than 4294967294 milliseconds
    /// (49.7 days) is shortened to that.
    /// <param name="step">The async step to execute; its result is the pause before the next run.</param>
    /// <param name="ct">The cancellation token to stop the loop.</param>
    /// <param name="onError">Handler invoked when a step throws; its return value is the pause before the next attempt.</param>
    let run (step: unit -> Task<TimeSpan>) (ct: Threading.CancellationToken) (onError: exn -> TimeSpan) : Task =
        let t =
            backgroundTask {
                while not ct.IsCancellationRequested do
                    let mutable ownCancellation = false
                    let mutable pause = TimeSpan.Zero

                    try
                        let! p = step ()
                        pause <- p
                    with
                    | :? OperationCanceledException when ct.IsCancellationRequested -> ownCancellation <- true
                    | ex ->
                        pause <-
                            try
                                onError ex
                            with _ ->
                                TimeSpan.Zero

                    if not ownCancellation then
                        if pause >= shortestDelay then
                            try
                                do! Task.Delay((min pause longestDelay), ct)
                            with :? OperationCanceledException ->
                                ()
                        else
                            do! Task.Yield()
            }

        t :> Task
