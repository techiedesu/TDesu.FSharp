namespace TDesu.FSharp.Tests

open System
open NUnit.Framework
open TDesu.FSharp.IO

[<TestFixture>]
type DisposableTests() =

    [<Test>]
    member _.``combine disposes all in reverse order``() =
        let mutable order = []
        let d1 = Disposable.create (fun () -> order <- 1 :: order)
        let d2 = Disposable.create (fun () -> order <- 2 :: order)
        let d3 = Disposable.create (fun () -> order <- 3 :: order)
        let combined = Disposable.combine [ d1; d2; d3 ]
        combined.Dispose()
        // disposed in reverse: d3(3), d2(2), d1(1); prepend → [1; 2; 3]
        equals (order |> List.toArray) [| 1; 2; 3 |]

    [<Test>]
    member _.``createOnce runs cleanup only once``() =
        let mutable count = 0
        let d = Disposable.createOnce (fun () -> count <- count + 1)
        d.Dispose()
        d.Dispose()
        d.Dispose()
        equals count 1

    [<Test>]
    member _.``DeferStack runs cleanups in LIFO order``() =
        let mutable order = []

        do
            use stack = Disposable.deferStack ()
            stack.Add(fun () -> order <- 1 :: order)
            stack.Add(fun () -> order <- 2 :: order)
            stack.Add(fun () -> order <- 3 :: order)
        // LIFO: 3, 2, 1 — prepend gives [1; 2; 3]
        equals (order |> List.toArray) [| 1; 2; 3 |]

    [<Test>]
    member _.``DeferStack dispose is idempotent``() =
        let mutable count = 0
        let stack = Disposable.deferStack ()
        stack.Add(fun () -> count <- count + 1)

        (stack :> IDisposable).Dispose()
        (stack :> IDisposable).Dispose()
        (stack :> IDisposable).Dispose()

        equals count 1

    [<Test>]
    member _.``DeferStack Dismiss drops the earlier cleanups and keeps the later ones``() =
        let mutable ran = []

        do
            use stack = Disposable.deferStack ()
            stack.Add(fun () -> ran <- "dismissed" :: ran)
            stack.Dismiss()
            stack.Add(fun () -> ran <- "kept" :: ran)

        equals (List.toArray ran) [| "kept" |]

    [<Test>]
    member _.``DeferStack rolls back a failed task and leaves a committed one alone``() =
        let mutable disposed = 0

        let acquire (fail: bool) =
            task {
                use rollback = Disposable.deferStack ()
                rollback.Add(fun () -> disposed <- disposed + 1)
                do! System.Threading.Tasks.Task.Yield()

                if fail then
                    failwith "setup failed"

                rollback.Dismiss()
            }

        (acquire false).GetAwaiter().GetResult()
        equals disposed 0

        let error =
            Assert.Throws<Exception>(fun () -> (acquire true).GetAwaiter().GetResult())

        equals error.Message "setup failed"
        equals disposed 1

    [<Test>]
    member _.``DeferStack reports aggregated dispose errors in occurrence order``() =
        let stack = Disposable.deferStack ()
        stack.Add(fun () -> failwith "first") // added first, runs last (LIFO)
        stack.Add(fun () -> failwith "second") // added second, runs first (LIFO)

        let ex =
            Assert.Throws<AggregateException>(fun () -> (stack :> IDisposable).Dispose())

        equals (ex.InnerExceptions |> Seq.map (fun e -> e.Message) |> Seq.toArray) [| "second"; "first" |]
