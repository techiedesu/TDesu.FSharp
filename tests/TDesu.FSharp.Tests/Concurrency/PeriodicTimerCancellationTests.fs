namespace TDesu.FSharp.Tests

open System
open System.Threading
open System.Threading.Tasks
open NUnit.Framework
open TDesu.FSharp.Operators
open TDesu.FSharp.Tasks
open TDesu.FSharp.Concurrency

[<TestFixture>]
type PeriodicTimerCancellationTests() =

    [<Test>]
    member _.``startCounted invokes the action with sequentially increasing tick indices``() =
        task {
            // ARRANGE
            let seen = ResizeArray<int>()
            use cts = new CancellationTokenSource()

            let action tick =
                task {
                    seen.Add tick

                    if seen.Count >= 3 then
                        cts.Cancel()
                }

            // ACT
            let _ =
                PeriodicTimer.startCounted (TimeSpan.FromMilliseconds 20.) action cts.Token ignore

            let! reached = Task.waitUntil (TimeSpan.FromSeconds 2.) (fun () -> seen.Count >= 3)

            // ASSERT
            isTrue reached
            equals (seen |> Seq.toList) [ 0; 1; 2 ]
        }

    [<Test>]
    member _.``cancelling the token stops the loop and completes the returned task``() =
        task {
            // ARRANGE
            let mutable count = 0
            use cts = new CancellationTokenSource()
            let action () = task { count <- count + 1 }

            // ACT
            let loopTask =
                PeriodicTimer.start (TimeSpan.FromMilliseconds 20.) action cts.Token ignore

            let! ticked = Task.waitUntil (TimeSpan.FromSeconds 2.) (fun () -> count >= 2)
            isTrue ticked
            cts.Cancel()

            let! completed =
                Task.waitUntil (TimeSpan.FromSeconds 2.) (fun () -> loopTask.IsCompleted)

            // ASSERT
            isTrue completed
            equals loopTask.Status TaskStatus.RanToCompletion
        }

    [<Test>]
    member _.``the loop keeps ticking after the action throws, and onError observes the exception``() =
        task {
            // ARRANGE
            let mutable tickCount = 0
            let errors = ResizeArray<exn>()
            use cts = new CancellationTokenSource()

            let action () =
                task {
                    tickCount <- tickCount + 1

                    if tickCount = 1 then
                        failwith "boom"

                    if tickCount >= 3 then
                        cts.Cancel()
                }

            let onError (ex: exn) = errors.Add ex

            // ACT
            let _ = PeriodicTimer.start (TimeSpan.FromMilliseconds 20.) action cts.Token onError
            let! reached = Task.waitUntil (TimeSpan.FromSeconds 2.) (fun () -> tickCount >= 3)

            // ASSERT
            isTrue reached
            equals tickCount 3
            equals errors.Count 1
            equals errors[0].Message "boom"
        }

    [<Test>]
    member _.``startCounted advances the tick index even when an attempt throws``() =
        task {
            // ARRANGE
            let seen = ResizeArray<int>()
            use cts = new CancellationTokenSource()

            let action tick =
                task {
                    seen.Add tick

                    if seen.Count <= 2 then
                        failwith "boom"

                    if seen.Count >= 5 then
                        cts.Cancel()
                }

            // ACT
            let _ =
                PeriodicTimer.startCounted (TimeSpan.FromMilliseconds 5.) action cts.Token ignore

            let! reached = Task.waitUntil (TimeSpan.FromSeconds 2.) (fun () -> seen.Count >= 5)

            // ASSERT
            isTrue reached
            equals (seen |> Seq.toList) [ 0; 1; 2; 3; 4 ]
        }

    [<Test>]
    member _.``start does not block the caller's thread when interval is TimeSpan.Zero``() =
        task {
            // ARRANGE — a real external deadline bounds the loop so this test cannot hang even if
            // the fix regresses; the loop must still return control long before this fires.
            use cts = new CancellationTokenSource()
            cts.CancelAfter(TimeSpan.FromMilliseconds 800.)
            let action () = task { return () }

            // ACT
            let loopTask = PeriodicTimer.start TimeSpan.Zero action cts.Token ignore

            // ASSERT: the call above returned before the external deadline could have fired, so
            // the loop must still be running in the background rather than already finished.
            isFalse loopTask.IsCompleted

            let! completed =
                Task.waitUntil (TimeSpan.FromSeconds 2.) (fun () -> loopTask.IsCompleted)

            isTrue completed
        }

    [<Test>]
    member _.``startCounted does not block the caller's thread when interval is TimeSpan.Zero``() =
        task {
            use cts = new CancellationTokenSource()
            cts.CancelAfter(TimeSpan.FromMilliseconds 800.)
            let action (_: int) = task { return () }

            let loopTask = PeriodicTimer.startCounted TimeSpan.Zero action cts.Token ignore

            isFalse loopTask.IsCompleted

            let! completed =
                Task.waitUntil (TimeSpan.FromSeconds 2.) (fun () -> loopTask.IsCompleted)

            isTrue completed
        }

    [<Test>]
    member _.``start reports a cancellation raised through a token other than its own via onError``() =
        task {
            use cts = new CancellationTokenSource() // the loop's own token: never cancelled here
            use foreignCts = new CancellationTokenSource()
            foreignCts.Cancel()

            let mutable ticks = 0
            let errors = ResizeArray<exn>()

            let action () =
                task {
                    ticks <- ticks + 1
                    foreignCts.Token.ThrowIfCancellationRequested()
                    return ()
                }

            let _ =
                PeriodicTimer.start (TimeSpan.FromMilliseconds 5.) action cts.Token (fun ex -> errors.Add ex)

            let! reached = Task.waitUntil (TimeSpan.FromSeconds 2.) (fun () -> ticks >= 5)
            cts.Cancel()

            isTrue reached
            isTrue (errors.Count > 0)
        }

    [<Test>]
    member _.``start rejects a negative interval``() =
        %Assert.Throws<ArgumentException>(fun () ->
            PeriodicTimer.start
                (TimeSpan.FromMilliseconds -1.)
                (fun () -> task { return () })
                CancellationToken.None
                ignore
            |> ignore
        )

    [<Test>]
    member _.``startCounted rejects a negative interval``() =
        %Assert.Throws<ArgumentException>(fun () ->
            PeriodicTimer.startCounted
                (TimeSpan.FromMilliseconds -1.)
                (fun (_: int) -> task { return () })
                CancellationToken.None
                ignore
            |> ignore
        )

[<TestFixture>]
type PeriodicTimerStartImmediateTests() =

    [<Test>]
    member _.``runs the action immediately, well before the first interval elapses``() =
        task {
            // ARRANGE
            use cts = new CancellationTokenSource()
            let sw = Diagnostics.Stopwatch.StartNew()
            let mutable firstTickMs = -1L

            let action () =
                task {
                    if firstTickMs < 0L then
                        firstTickMs <- sw.ElapsedMilliseconds

                    cts.Cancel()
                }

            // ACT
            let _ =
                PeriodicTimer.startImmediate (TimeSpan.FromSeconds 5.) action cts.Token ignore

            let! reached = Task.waitUntil (TimeSpan.FromSeconds 2.) (fun () -> firstTickMs >= 0L)

            // ASSERT
            isTrue reached
            isTrue (firstTickMs < 1000L) // nowhere near the 5-second interval
        }

    [<Test>]
    member _.``keeps running after the action throws, and onError observes the exception``() =
        task {
            // ARRANGE
            let mutable tickCount = 0
            let errors = ResizeArray<exn>()
            use cts = new CancellationTokenSource()

            let action () =
                task {
                    tickCount <- tickCount + 1

                    if tickCount = 1 then
                        failwith "boom"

                    if tickCount >= 3 then
                        cts.Cancel()
                }

            // ACT
            let _ =
                PeriodicTimer.startImmediate (TimeSpan.FromMilliseconds 20.) action cts.Token (fun ex -> errors.Add ex)

            let! reached = Task.waitUntil (TimeSpan.FromSeconds 2.) (fun () -> tickCount >= 3)

            // ASSERT
            isTrue reached
            equals tickCount 3
            equals errors.Count 1
            equals errors[0].Message "boom"
        }

    [<Test>]
    member _.``cancelling the token stops the loop and completes the returned task``() =
        task {
            // ARRANGE
            let mutable count = 0
            use cts = new CancellationTokenSource()
            let action () = task { count <- count + 1 }

            // ACT
            let loopTask =
                PeriodicTimer.startImmediate (TimeSpan.FromMilliseconds 20.) action cts.Token ignore

            let! ticked = Task.waitUntil (TimeSpan.FromSeconds 2.) (fun () -> count >= 2)
            isTrue ticked
            cts.Cancel()

            let! completed =
                Task.waitUntil (TimeSpan.FromSeconds 2.) (fun () -> loopTask.IsCompleted)

            // ASSERT
            isTrue completed
            equals loopTask.Status TaskStatus.RanToCompletion
        }

    [<Test>]
    member _.``startImmediate does not block the caller's thread when interval is TimeSpan.Zero``() =
        task {
            use cts = new CancellationTokenSource()
            cts.CancelAfter(TimeSpan.FromMilliseconds 800.)
            let action () = task { return () }

            let loopTask = PeriodicTimer.startImmediate TimeSpan.Zero action cts.Token ignore

            isFalse loopTask.IsCompleted

            let! completed =
                Task.waitUntil (TimeSpan.FromSeconds 2.) (fun () -> loopTask.IsCompleted)

            isTrue completed
        }

[<TestFixture>]
type PeriodicTimerRunTests() =

    [<Test>]
    member _.``honours the pause a step answers with``() =
        task {
            // ARRANGE
            use cts = new CancellationTokenSource()
            let sw = Diagnostics.Stopwatch.StartNew()
            let times = ResizeArray<int64>()
            let pause = TimeSpan.FromMilliseconds 150.

            let step () =
                task {
                    times.Add(sw.ElapsedMilliseconds)

                    if times.Count >= 3 then
                        cts.Cancel()

                    return pause
                }

            // ACT
            let _ = PeriodicTimer.run step cts.Token (fun _ -> TimeSpan.Zero)
            let! reached = Task.waitUntil (TimeSpan.FromSeconds 2.) (fun () -> times.Count >= 3)

            // ASSERT
            isTrue reached
            isTrue (times[1] - times[0] >= 100L) // clear of a busy-loop reading as "honoured"
            isTrue (times[2] - times[1] >= 100L)
        }

    [<Test>]
    member _.``uses onError's pause after a throw, and keeps running``() =
        task {
            // ARRANGE
            use cts = new CancellationTokenSource()
            let sw = Diagnostics.Stopwatch.StartNew()
            let times = ResizeArray<int64>()
            let mutable count = 0

            let step () =
                task {
                    count <- count + 1
                    times.Add(sw.ElapsedMilliseconds)

                    if count = 1 then
                        failwith "boom"

                    if count >= 3 then
                        cts.Cancel()

                    return TimeSpan.FromMilliseconds 10.
                }

            // ACT
            let _ = PeriodicTimer.run step cts.Token (fun _ -> TimeSpan.FromMilliseconds 200.)
            let! reached = Task.waitUntil (TimeSpan.FromSeconds 2.) (fun () -> count >= 3)

            // ASSERT
            isTrue reached
            equals count 3
            // The gap after the throw reflects onError's 200ms answer, not the step's normal 10ms.
            isTrue (times[1] - times[0] >= 150L)
        }

    [<Test>]
    member _.``a cancellation that is not the loop's own is reported and paused on, not spun on``() =
        task {
            // ARRANGE
            use cts = new CancellationTokenSource()
            let errors = ResizeArray<exn>()
            let mutable count = 0

            // An inner deadline: cancelled by a token the loop knows nothing about.
            let step () =
                task {
                    count <- count + 1

                    if count >= 3 then
                        cts.Cancel()

                    raise (OperationCanceledException "inner deadline")
                    return TimeSpan.Zero
                }

            // ACT
            let _ =
                PeriodicTimer.run
                    step
                    cts.Token
                    (fun ex ->
                        errors.Add ex
                        TimeSpan.FromMilliseconds 50.
                    )

            let! reached = Task.waitUntil (TimeSpan.FromSeconds 2.) (fun () -> count >= 3)

            // ASSERT
            isTrue reached
            // Every foreign cancellation reached onError; the loop's own, on the third step, did not.
            equals errors.Count 2
        }

    [<Test>]
    member _.``cancelling the token stops the loop and completes the returned task``() =
        task {
            // ARRANGE
            let mutable count = 0
            use cts = new CancellationTokenSource()

            let step () =
                task {
                    count <- count + 1
                    return TimeSpan.FromSeconds 5.
                }

            // ACT
            let loopTask = PeriodicTimer.run step cts.Token (fun _ -> TimeSpan.Zero)
            let! ticked = Task.waitUntil (TimeSpan.FromSeconds 2.) (fun () -> count >= 1)
            isTrue ticked
            cts.Cancel()

            let! completed =
                Task.waitUntil (TimeSpan.FromSeconds 2.) (fun () -> loopTask.IsCompleted)

            // ASSERT
            isTrue completed
            equals loopTask.Status TaskStatus.RanToCompletion
        }

    [<Test>]
    member _.``run does not block the caller's thread when a step answers TimeSpan.Zero``() =
        task {
            use cts = new CancellationTokenSource()
            cts.CancelAfter(TimeSpan.FromMilliseconds 800.)
            let step () = task { return TimeSpan.Zero }

            let loopTask = PeriodicTimer.run step cts.Token (fun _ -> TimeSpan.Zero)

            isFalse loopTask.IsCompleted

            let! completed =
                Task.waitUntil (TimeSpan.FromSeconds 2.) (fun () -> loopTask.IsCompleted)

            isTrue completed
        }

    [<Test>]
    member _.``run still yields when onError itself throws, instead of spinning with no pause at all``() =
        task {
            use cts = new CancellationTokenSource()
            cts.CancelAfter(TimeSpan.FromMilliseconds 800.)
            let step () : Task<TimeSpan> = task { return failwith "boom" }

            let loopTask = PeriodicTimer.run step cts.Token (fun _ -> failwith "onError boom")

            isFalse loopTask.IsCompleted

            let! completed =
                Task.waitUntil (TimeSpan.FromSeconds 2.) (fun () -> loopTask.IsCompleted)

            isTrue completed
        }
