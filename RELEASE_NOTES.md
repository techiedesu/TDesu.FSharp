## 3.1.0

### Regressions since 3.0.1 and behaviour changes: read before upgrading
Two regressions that 3.0.1 introduced are fixed. Upgrade from 3.0.1 if you use either:
- `Memoize.create` and `withTtl` kept an exception thrown by `f` for the life of the process, so one transient
  failure made the key unusable. A failed computation is no longer cached.
- `TemporaryFileStream()` created a file readable by every local user on Unix (`0644` under the usual umask).
  It is `0600` again.

Code that relied on the old behaviour sees these changes:
- `ChannelWorker.start`/`startBounded` handlers and `PeriodicTimer` actions no longer run on the caller's
  `SynchronizationContext`. Started from a UI thread, they run on the thread pool and have to post to the UI.
- `TaskGroup.WaitAll` throws `OperationCanceledException` when the parent token was canceled; it used to
  report success with the work abandoned.
- `Retry.withBackoff`, `withDelay` and `tryWithBackoff`: once your token is canceled, a cancellation seen
  through a token linked to it ends the task `Canceled`, not `InvalidOperationException` (or `Error`).
- `Timeout.after`/`afterLinked` report `TimeoutException` for work that observes the deadline through a token
  of its own. The price: an unrelated cancellation raised after the deadline has passed is reported as a
  timeout too. `afterLinked` reports the parent's cancellation when the parent was canceled first.
- `ChannelWorker` `PostAsync` canceled by its caller throws with the caller's token.
- Only the half-open probe can close or reopen a `CircuitBreaker`.
- `PeriodicTimer.start`, `startCounted` and `startImmediate` reject an interval above 49.7 days, which used to
  spin or fault; an interval under 1 ms no longer keeps the calling thread.
- `SlidingWindowLimiter(maxRequests, window)` measures time with a monotonic clock instead of the system time.
- `Guard.positive`, `notNegative` and `inRange` reject NaN.
- `Parse.Int` and `Parse.Int64` parse with the invariant culture, as `Int32.tryParse` has since 3.0.0.
- `CollectionComparer.forList` compares elements as its hash does: lists holding distinct arrays of equal
  content are no longer equal, and a list holding `nan` equals itself.
- `Bytes.regionEquals` throws for a negative length instead of returning `true`.

### Added
- A `net10.0` build beside `netstandard2.1`. It needs only `FSharp.Core`.
- `File.writeAtomic`, `writeAtomicAsync`, `writeAtomicWith`, `createNew`, `createNewWith` (`net10.0` only):
  replace a file through a flushed temporary file and an overwriting rename. `writeAtomicWith` streams the
  content and keeps the old file unless the writer returns `Ok`. A rename Windows refuses because the file is
  open is retried for 127 ms. The new file has its own permissions; the README shows how to keep the old ones.
  `netstandard2.1` has no atomic primitive for this, so these functions do not exist there.
- `AsyncGate` and `KeyedGate<'Key>`: async locks, global or per key, that keep call order, do not resume on the
  caller's `SynchronizationContext` and forget idle keys.
- `Retry.withSchedule`: retry an operation returning `Result`, with the decision and the delay chosen per error.
- `CircuitBreaker` `Run(ct, f)`: a call abandoned through the caller's `ct` is not counted as a failure.
  `Run(f)` counts every exception, as before.
- `TDesu.FSharp.Json.JsonElement.tryProperty`/`tryString`/`tryInt64` (`net10.0` only): read untrusted JSON
  without the exceptions the `System.Text.Json` "Try" methods throw.
- `BoundedDict.TryAdd`: add only when absent, evicting the oldest.
- `Stream.readUpTo`: read a stream into an array, or `Error` once it holds more than the given bytes.
- `Disposable.DeferStack.Dismiss`: forget the registered cleanups once ownership has moved on, so a
  `DeferStack` can roll back a half-built object, including in `task { }`, where `reraise` is unavailable.
- `String.tryUtf8ByteCountV`: the UTF-8 size of a string, or `ValueNone` for null or an unpaired surrogate,
  without the exception a strict encoder throws.

### Fixed
- `Memoize`, `SingleFlight` and `KeyedGate` accept `unit` and `None` as keys.
- `Union.caseName`/`caseNames` work for internal unions and unions with a private representation.
- `PeriodicTimer.run` shortens a pause longer than a timer can hold instead of faulting.
- `CircuitBreaker` with `Cooldown = TimeSpan.MaxValue` stays open; it never opened.
- `Retry.backoffDelay` with a zero base delay no longer throws for a large attempt number.
- `Disposable.combine` and `DeferStack` keep the stack trace of a single failure.
- `ValueStringBuilder.Append` of the builder's own span is safe while the buffer grows.
- `Stream.copyUpTo` clears its pooled buffer before returning it.
- The package no longer references `Microsoft.SourceLink.GitHub`, whose dependency has a security advisory;
  the .NET SDK provides SourceLink.

## 3.0.1

### Fixed
- `PeriodicTimer.start`/`startCounted`: a cancellation raised through a token other than the
  loop's own is reported via `onError`, like every other failure, instead of being swallowed
  unconditionally — `startImmediate`/`run` already did this. A negative `interval` is now
  rejected; zero still runs the loop as fast as the scheduler allows.
- `Stream.copyUpTo` rejects a negative `maxBytes` instead of reporting `Ok` after a zero-length
  read that a negative budget produces.
- `Memoize.create`/`withTtl`: concurrent first-time (or, for `withTtl`, concurrent expired) callers
  of the same key now share one execution of `f`, the same guarantee `createAsync`/`withTtlAsync`
  already gave via `SingleFlight`. Routes through `Lazy<'T>` stored in the dictionary; a cache hit
  still allocates nothing.
- `TaskGroup.Run` now matches the exception's own `CancellationToken` against the group's token
  (not just whether the group happens to be cancelled already) before treating a cancellation as
  its own, so a second task's unrelated cancellation is no longer dropped once an earlier failure
  has already cancelled the group.
- `TaskGroup.WaitAll` now also waits for a task added via `Run` while it is already awaiting
  earlier ones, instead of only the snapshot taken when it was first called.
- `Bytes.constantTimeEquals` now delegates to
  `System.Security.Cryptography.CryptographicOperations.FixedTimeEquals`. A null array is equal to
  nothing (not even another null or an empty array) instead of throwing.
- `TemporaryFileStream`'s default (no explicit path) constructor now creates its backing file
  atomically (`FileMode.CreateNew` against a self-generated candidate name) instead of
  `Path.GetTempFileName()` followed by a separate reopen.

### Docs
- `Task.runSynchronously`/`getResult`: documented that blocking from a thread with a captured
  `SynchronizationContext` can deadlock, since `ConfigureAwait(false)` at the call site cannot
  change how the awaited task's own continuation resumes.
- `TemporaryFileStream`: documented that an explicit `tempFileName` is opened exactly as any other
  `FileStream` would open it, including following a symlink/reparse point — `netstandard2.1` has no
  portable way to refuse that.

## 3.0.0

A full review of the library, every finding reproduced against 2.2.0 before it was fixed and
pinned by a test that fails on 2.2.0. Major version because several fixes change behaviour a caller
could have depended on, and misleading or duplicate API is removed.

### Breaking
- `option {}`: `Return` no longer turns a null into `None` (`return ()` was `None`, so every
  successful unit pipeline read as a failure); `Zero` is `Some ()` and `Combine` short-circuits on
  `None`, so an early `return! None` / `do! None` now stops the workflow instead of being skipped.
  `if c then return v` without `else` no longer compiles, as in `result {}`.
- `taskResult {}` always returns a `Task`: an exception in the synchronous prefix faults it instead
  of escaping at construction.
- `ValueStringBuilder.ToString()` no longer disposes; the caller owns exactly one `Dispose`. With the
  old behaviour a `let` (not `let mutable`) builder returned its pooled array twice, and two later
  renters shared one buffer.
- `CircuitBreaker.create` returns a `Breaker` with a generic `Run<'T>`, so one breaker guards calls
  of any result type (`breaker (fun () -> …)` → `breaker.Run(fun () -> …)`); `State` is internal.
- `Task.parallelThrottle` / `parallelThrottleUnit` take a `CancellationToken` before the work
  function (`maxConcurrent items ct f`) and reject `maxConcurrent <= 0` (0 used to hang forever).
- `CancellationToken.linked` returns one `CancellationTokenSource` instead of a tuple whose second
  half leaked its timer when not disposed.
- Integer `tryParse`/`tryParseV` are culture-invariant: under a locale whose negative sign is not
  `-` (66 of them, e.g. `ar-001`), `Int64.tryParse "-42"` was `None`.
- `String.startsWith` / `endsWith` / `startsWithAny` (and the `String.StartsWithAny` pattern) are
  ordinal, like their siblings; `startsWith "\u200d" "abc"` was `true`.
- `DateTime.tryParseInv*` keep `Z` as UTC (`RoundtripKind`) instead of converting to host-local
  time; `DateTimeOffset.tryParseInv*` assume UTC for an offset-less string instead of the host's
  offset. `Decimal.tryParseInv*` accept a trailing sign.
- `Bytes.xor` throws on arrays of different lengths instead of silently truncating.
- `Retry.withBackoff` / `withDelay` reject a negative delay (it meant an infinite wait), cap the
  backoff at `Retry.maxBackoffDelay` (1 min), and no longer retry a cancellation: the caller's own
  token cancels, a foreign one faults with `InvalidOperationException` (the OCE inside).
  `tryWithBackoff` propagates the caller's cancellation instead of returning it as `Error`.
- `Task.map` / `bind` on a completed input rethrow the original cancellation exception, as the
  builder path always did.
- `Result.requireNotNull` is constrained to reference types (a struct could never fail it).
- Removed: `Operators.isNotNull` (obsolete since 1.x, use `isNotNullRef`), `Operators.inc` (use
  `Byref.inc`), `Option.map2`/`map3` (FSharp.Core has them).
- `ResizeArray.sortBy` is stable and projects each element once.

### Fixed
- `Task.runSynchronously` no longer swallows a fault or cancellation that happened before the call.
- `PeriodicTimer.run/start/startCounted/startImmediate` yield when the pause is zero (a synchronous
  step used to run the loop on the caller's thread forever), and a throwing `onError` no longer
  removes the pause. `startCounted` advances its index on failed ticks too.
- `TaskGroup` treats only its own cancellation as quiet; a foreign one is a failure. `Token` is
  readable after `Dispose`; task tracking is thread-safe.
- `ChannelWorker`: `startBounded` disposes its token registration; `Post` after shutdown drops the
  item; `onError` is not called for an ordinary cancellation.
- `SlidingWindowLimiter` is a real sliding window (it was a fixed window admitting 2× the limit at
  a boundary); `Count` respects the clock.
- `CircuitBreaker`: a call that started before the circuit opened no longer re-closes it when it
  succeeds afterwards; half-open admits exactly one probe.
- `Timeout.after/afterLinked` decide own timeout vs caller cancellation by the exception's token.
  They are cooperative, and the docs now say so.
- `Memoize`: `withTtl` stamps an entry when the factory finishes, not when it starts (a factory
  slower than the TTL never cached); `create` and the async variants no longer allocate on a hit;
  TTL uses a monotonic clock.
- `UnixTime.seconds()` disagreed with `milliseconds()` about half the time, running a second behind.
- `Union.caseNames` returns a copy (the cached array could be corrupted by a caller);
  `caseName` no longer boxes struct unions.
- `String.replaceEndLines "\r\n"` no longer triples line breaks; `truncate` no longer splits a
  surrogate pair; identifier case conversion is culture-invariant.
- `DeferStack.Dispose` is idempotent; aggregated dispose errors keep occurrence order.
- `Hash.ofSeq/ofArray/ofList` and the `CollectionComparer`s treat null as empty instead of throwing.
- `TemporaryFileStream` uses `DeleteOnClose` (a missed `Dispose` no longer leaks the file) and
  forwards the span/memory/async overloads. `Stream.copyUpTo` no longer reads far past a small cap.
- `ArrayPool.withCopy` returns its buffer when the copy throws. `Numeric.lerp 1e16 1.0 1.0` is `1.0`.
- `Validation.valueOrFail` puts the errors in the exception message.
- `Retry` and `CircuitBreaker` keep the original stack trace.

### Added
- `ArrayPool.useBytesClearing` / `usePooledClearing` / `withCopyClearing` / `returnBytesClearing`,
  which zero the array on return — for key material.
- `Parse.DoubleInv` / `DecimalInv` / `SingleInv` / `DateTimeInv` / `DateTimeOffsetInv` patterns.
- `For` and `While` in `result {}`, `option {}` and `taskResult {}`.
- `Retry.maxBackoffDelay`, `Retry.backoffDelay`.

## 2.2.0

### Added
- `Concurrency.SingleFlight<'TKey, 'TValue>`: one run per key at a time. A call for a key whose
  work is already running joins that run and gets the same value, exception or cancellation; once
  the run completes the key is free and nothing is remembered, so a failure is never replayed.
  The key is freed before the result is published, so a continuation asking again starts a fresh
  run. A joiner that wants to stop waiting sooner bounds its own wait with `WaitAsync(ct)`; the run
  carries on for the others. Written for a consumer whose three download workers each opened their
  own connection, key exchange and authorization import to the same Telegram data centre at once:
  one import was accepted and two refused, 60-70 times a day.

### Changed
- `Memoize.createAsync` and `Memoize.withTtlAsync` run `f` once for concurrent misses on one key.
  Both used to call `f` once per caller until the first result landed — `createAsync` documented it
  ("f may execute more than once per key") — so a cold cache under load did the expensive work as
  many times as there were callers. A failure is still not cached: everyone who shared the failed
  call sees it, and the next call runs `f` again. Signatures are unchanged.

## 2.1.1

### Changed
- `Task.map`, `Task.bind` and `Task.ignore` return without starting a state machine when their
  input task has already completed successfully — the usual case in a request pipeline, where the
  awaited work is a cache hit or a buffered read. Measured against the `task { let! v = t in
  return f v }` shape they replace (BenchmarkDotNet, ShortRun, in-process, .NET 10, i9-12900K):
  `map` 27.9 ns → 3.26 ns, `bind` → 3.50 ns, `ignore` → 0.19 ns and no allocation at all. A task
  that completes later still goes through the builder and measures the same as before.

  The shortcut keeps the builder's contract rather than the obvious `Task.FromResult(f t.Result)`:
  a mapper that throws yields a faulted task, one that raises `OperationCanceledException` yields a
  cancelled task (including when the exception carries no cancelled token, which `Task.FromCanceled`
  rejects), and neither ever throws synchronously at the call site. `TaskTests` now pins all of
  these, and `TaskCombinatorBenchmark` pins the shortcut itself.

## 2.1.0

Three additions to `Concurrency` and a new `Union` module, each replacing a pattern a consumer had
been hand-rolling: sixteen background loops sharing the same `while`/`try`/`Task.Delay`/`with _ ->
()` shape whose first pass has to run at startup rather than after the first wait, a bounded update
queue built around a raw `SemaphoreSlim` with both a drop-and-report post and a wait-for-room post,
and an uncached `FSharpValue.GetUnionFields` call on every one of a high-volume stream of routed
messages just to read back the case it was already routing on.

### Added
- `PeriodicTimer.startImmediate` -- like `start`, but the first run happens immediately instead of
  waiting out the first interval. Cancellation and error handling are unchanged: a throwing run is
  reported to `onError` and the loop keeps going, and the returned task completes (never faults)
  once the token fires
- `PeriodicTimer.run` -- a loop whose own step decides the pause before the next run, for loops that
  need to tighten up when busy and back off when idle instead of ticking on a fixed `interval`.
  `step: unit -> Task<TimeSpan>` returns that pause directly; a throwing step's pause comes from
  `onError: exn -> TimeSpan` instead of a fixed retry cadence. In both loops only a cancellation
  that is `ct`'s own ends the loop quietly: an `OperationCanceledException` raised for any other
  reason — an inner deadline, a foreign token — is reported like any failure and waited out, so a
  step that keeps being cancelled is paused between attempts rather than spun on
- `ChannelWorker.startBounded` and `ChannelWorker.BoundedHandle<'T>` -- a
  `System.Threading.Channels`-backed counterpart to `start`/`Handle<'T>`, for a producer that must
  not be left to outrun its handler by growing an unbounded queue underneath it. `TryPost` keeps the
  never-blocks, false-when-full contract the hand-rolled version had; `PostAsync` is the
  wait-for-room half it did not have. Cancelling the worker's token is still the abandon-the-queue
  shutdown `start` has always had; `BoundedHandle.Complete()` is the new, graceful one -- it refuses
  further posts but lets everything already queued finish, and `Completion` completes only once that
  drain does
- `Union.caseName` / `Union.caseNames` -- the case name a union value was built with, and every case
  name of a union type in declaration order. Reading the case name back out of
  `FSharpValue.GetUnionFields` on every message of a routed stream repeats the same reflection
  lookup every time; `caseName` reads the tag through a `FSharpValue.PreComputeUnionTagReader`
  compiled once per union type and cached from then on. Raises `ArgumentException` for a type that
  is not an F# union

### Tests
- 561 tests to 578: cancellation and error-recovery coverage for `startImmediate` and `run` matching
  the existing `start`/`startCounted` suite, `startBounded` coverage for back pressure, ordering,
  error recovery and both shutdown paths, and `Union` coverage for a multi-case union with and
  without fields, case-name order, and the non-union `ArgumentException`

## 2.0.0

A loop for `task { }` code that used to be written as recursion, and eight `Result` functions
handed back to FSharp.Core. The removals are the reason for the major number: nothing that calls
them changes, but the library's own policy counts a removal as breaking, and a 2.0 says so.

### Added
- `Task.loop` and the `Loop<'State, 'Result>` union it returns (`Loop.Continue state` /
  `Loop.Stop result`). `return! step next` inside a `task { }` is not a tail call: the builder awaits
  the inner task, so every activation stays registered as the continuation of the one after it. A
  receive loop written that way was measured retaining 568 bytes per iteration until its connection
  dropped — one state-machine box per frame, independent of frame size — and overflowing a 1 MB
  thread-pool stack between 1,000 and 1,500 iterations once the awaited reads completed
  synchronously, which a socket read does whenever the data is already buffered. `Task.loop` runs
  the step from one `while`, so the same code runs in constant heap and stack. The test drives a
  million synchronous steps; the recursive form did not survive two thousand

### Removed
- `Result.map`, `bind`, `mapError`, `isOk`, `isError`, `defaultValue`, `defaultWith` and `toOption`.
  FSharp.Core 9 ships all eight under the same names with the same shapes, and F# resolves
  `Result.map` across every module of that name in scope, so a caller that opens `TDesu.FSharp`
  and writes `Result.map` now gets FSharp.Core's — same `inline`, same `InlineIfLambda`. Verified
  by building every consumer of this package against 2.0.0 without a source change. What stays in
  `Result` is what FSharp.Core lacks: `get`, `valueOr`, `orElse`, `orElseWith`, `tee`, `teeError`,
  `ofOption`, `zip`, `ignore`, `requireTrue`, `requireFalse`, `requireNotNull`, `catch`

## 1.5.0

Fills out the parsing surface and settles a culture question `1.4.1` left open.

### Added
- `tryParseV` returning `ValueOption` beside every `tryParse` — the parity the library already keeps
  between `Tasks/TaskOption.fs` and `Tasks/TaskVOption.fs`, which the parsers were the last place to
  be missing. `tryParse` stays the default: it composes with `List.choose`, `Option.map` and the rest
  of FSharp.Core, and `tryParseV` only pays off where the value stays out of them — a hot loop parsing
  millions of fields
- Parsers for the types that had none: `SByte`, `UInt16`, `UInt32`, `UInt64`, `DateTime`, `TimeSpan`
- `Char.tryParse` / `Char.tryParseV` — a string of any length but one is a failure, not a truncation
- `Version.tryParse` / `Version.tryParseV`
- `Enum.tryParse` / `tryParseIgnoreCase` / `tryParseV` / `tryParseVIgnoreCase`, generic over the enum
- `tryParseInv` / `tryParseInvV` on the six culture-sensitive modules — `Single`, `Double`, `Decimal`,
  `DateTime`, `DateTimeOffset`, `TimeSpan`. Text that came from a machine — a database column, a JSON
  number, a protocol field, a config value — is invariant by construction, and parsing it with
  `tryParse` makes the result depend on the host: `Double.tryParse "1.5"` is `None` on every locale
  whose decimal separator is a comma, which is most of Europe. `tryParseInv` pins
  `CultureInfo.InvariantCulture` so that text reads the same regardless of where the process runs.
  The naming follows the distinction this library already draws in `Char.toUpper`/`toUpperInv` and
  `String.toLower`/`toLowerInv`: the plain name follows the ambient culture, the `Inv` suffix pins the
  invariant one. `tryParse` is unchanged from `1.4.1` and is still the right call for text a person
  typed in their own locale, where the ambient culture is the question actually being asked
- The `Inv` numeric parsers (`Single`, `Double`, `Decimal`) explicitly request `NumberStyles.Float`
  and so refuse group separators, even though the ambient `tryParse` overloads accept them by BCL
  default. Under the invariant culture the group separator is a comma, so allowing it would read
  `"1,5"` as `15.0` — ten times the intended value, and silently. Machine-generated text never
  legitimately carries a group separator, so refusing it costs nothing and removes the corruption

### Not added, and why
- `DateOnly`, `TimeOnly`, `Int128`, `UInt128` and `Half` have no parser: the package targets
  `netstandard2.1` and none of those types exist there — verified by compiling each against the
  netstandard2.1 reference assemblies, which reports all five as undefined. `netstandard` has no
  version above 2.1, so the only way to reach them is to target .NET directly, which this package
  deliberately does not do

### Tests
- The parsing modules had no tests at all before this release; they now do, including a two-way
  culture-contract check — one test forces `ru-RU` and asserts `tryParseInv` is unmoved by it, a
  second forces the same culture and asserts `tryParse` does follow it, reading `"1,5"` as
  one-and-a-half and refusing `"1.5"`. 517 tests to 558

## 1.4.1

No API change — infrastructure, tests and formatting only.

### Added
- Tests for the modules that had none: `CancellationToken` helpers, `File`/`Directory`/`Path`,
  `TemporaryFileStream`, the `ArrayPool` helpers (including that the buffer is returned when the
  callback throws) and `PeriodicTimer` cancellation. 477 tests to 517
- `RELEASING.md`, documenting the release process `release.yml` already implements
- `manage.fsx benchcheck` — compiles the benchmark project, now gated in CI so benchmark code
  cannot rot into non-compiling code unnoticed
- `manage.fsx format` / `format --check`, gated in CI. The repository is formatted with
  Funtomatoes; the style is pinned in `.editorconfig` and the tool version in the manifest so
  neither can change the whole tree by surprise

### Changed
- `Concurrency/Concurrency.fs` split one file per type, the last multi-module file left
- `end_of_line = unset` dropped from `.editorconfig`: not a valid value

## 1.4.0

### Added
- `Byref`: in-place `inc`, `dec`, `setv`, `add`, `sub`, `mul`, `div` over a byref, generic via `LanguagePrimitives`
- `Array.valueTryFind`, `valueTryFindLast`, `valueChooseFirst`, `valueChooseLast` — the `tryFind` family returning `ValueOption`, so a lookup in a hot loop allocates nothing
- `EqualityComparer.create` / `createBy` — netstandard2.1 has no `EqualityComparer<'T>.Create`; the BCL added it in .NET 8
- `Seq.toResizeArray` — single pass, pre-sized when the source is an `ICollection<'T>`

### Changed
- `Array.ofMemoryStream` moved from `Collections/Streams.fs` to `Collections/Array.fs`. Same qualified name, same behaviour: F# does not allow one module to span two files (FS0248)
- Tests reorganised to mirror the source layout; no library change

## 1.3.0

### Removed
- Fable support. It was never real: 20 of 43 source files carried `#if FABLE_COMPILER`
  branches and the package shipped a `fable/` source copy, but the library has never
  compiled under Fable — it fails on `LinkedList<T>`, `Stack<T>.Enumerator`, `Stopwatch`,
  `ConfiguredTaskAwaitable` and `Interlocked.Exchange`. The conditionals, the `fable/`
  pack target, the `Fable` build configuration and the claim are gone.

Nothing changes for .NET consumers: the public surface is byte-identical, 551 members
before and after.

## 1.2.1

Documentation only; no API or behaviour change.

### Fixed
- The readme shipped inside the 1.2.0 package documented none of what 1.2.0 added. Every new API now has a readme entry and a runnable example
- Several readme and `docs/index.md` code blocks never compiled: missing `open` lines in the Operators, Task and Collections sections, a bare `dict` colliding with FSharp.Core's builtin, `Result.valueOr` needing a type annotation, and a `taskResult` Bind-overload ambiguity
- `docs/tutorial.fsx` opened a `TDesu.FSharp.MaybeBuilder` module that does not exist

## 1.2.0

### Added
- Comparison active patterns: `Eq`, `NEq`, `Lt`, `Gt`, `LtEq`, `GtEq`, `Between`
- Numeric: `clamp`, `lerp`, `inverseLerp`, `isBetween`, `zero`, `one`
- Enum: `hasFlag`, `addFlag`, `addFlagWhen`, `removeFlag`, `removeFlagWhen`
- ValueStringBuilder: stack-first string builder over a caller-supplied `Span`, growing into `ArrayPool`
- String: `equalsAny`, `containsAny`, `endsWithAny` and their char-set variants
- Option/ValueOption: `tryCast`, `ofPredicate`
- ResizeArray: `choose`, `mapi`, `rev`, `partition`, `tryFindIndex`, `forall`
- Seq: `tryMaxBy`, `tryMinBy`
- Stream: `copyUpTo` — bounded copy that fails past a byte cap instead of reading an unbounded stream

### Fixed
- `Disposable.combine` disposed nothing after the first child that threw; it now disposes all of them, aggregates the failures, and is idempotent
- `Task.parallelThrottle` disposed its semaphore while spawned tasks could still release it, surfacing unobserved `ObjectDisposedException`s when the loop threw
- `SlidingWindowLimiter` held its window one tick longer than configured and refused boundary requests with a zero wait time
- Null arguments raised `NullReferenceException` from a dereference in several helpers (notably `String.startsWithAny`); a null collection now reads as empty and a null mutation target throws `ArgumentNullException` naming the parameter

### Changed
- Partial active patterns carrying no value now return `bool`; the extracting ones return `ValueOption` via `[<return: Struct>]`. Both are allocation-free and unchanged at the use site
- `Operators.isNotNull` is renamed `isNotNullRef` and paired with a new `isNullRef`. The old name remains as an `[<Obsolete>]` alias and will be removed in 2.0
- Source split one module per file; no API change

## 1.1.0

### Changed
- StateMachine: removed `Builder`, `Definition`, and `apply` — use plain `match` expressions for transitions
- StateMachine: `tryApply` now takes `(state, result)` instead of `(definition, state, event)`

## 1.0.0

Initial public release.

### Core
- Operators: `^` (apply), `%` (ignore), `always`, `tee`, `swap`, `icast`/`ecast`
- Guard: `notNull`, `notEmpty`, `inRange`, `positive`
- UnixTime: cached high-resolution `seconds`/`milliseconds`
- String: 25+ pipeable wrappers (`contains`, `split`, `replace`, `truncate`, `toOption`, ...)
- Option: `toResult`, `zip`, `map2`/`map3`, `tee`, `ofString`
- Result: `defaultValue`, `orElse`, `zip`, `requireTrue`, `catch`, `tee`/`teeError`
- Validation: applicative error accumulation with `and!` support
- NumericParsing: `tryParse` for Int16–Int64, Double, Single, Decimal, Byte, Bool, Guid, DateTimeOffset
- Clock: `IClock` interface, `SystemClock`, `FakeClock` for testing
- StateMachine: lightweight FSM helpers (`goto`/`stay`/`fail`/`tryApply`) — use plain `match` for transitions

### Tasks
- Task: `map`, `bind`, `zip`/`zip3`, `catch`, `singleton`, `fireAndForget`, `parallelThrottle`
- TaskResult: `map`, `bind`, `mapError`, `defaultValue`, `tee`/`teeError`
- TaskGroup: structured concurrency with cancellation

### Collections
- Dictionary: `tryGetValue`, `getOrDefault`
- ResizeArray: full functional wrapper (`map`, `filter`, `fold`, `sort`, `tryFind`, ...)
- Seq/List: `tryMax`, `tryMin`, `tryAverage`
- Stack: `tryPeek`, `push`, `pop`, `reverse`

### Concurrency
- AtomicInt / AtomicInt64: thread-safe counters
- BoundedDict / BoundedQueue: auto-evicting bounded collections
- Signal: one-shot async notification
- PeriodicTimer: background recurring work
- ChannelWorker: sequential background processor
- SlidingWindowLimiter: rate limiting

### Resilience
- Retry: exponential backoff, fixed delay
- CircuitBreaker: threshold + cooldown
- Timeout: hard deadline with linked cancellation
- Memoize: sync/async with optional TTL
- Saga: transactional orchestration with compensation

### IO
- Env: `getVar`, `requireVar`, `getVarOr`
- Disposable: `deferStack`, `create`, `combine`, `createOnce`
- TemporaryFileStream: auto-deleting temp file backed stream
- File / Directory helpers

### Buffers
- Bytes: `xor`, `concat2`/`3`/`4`, `constantTimeEquals`, `slice`, `fill`
- ArrayPool: `useBytes`, `usePooled`, `withCopy`

### Hashing
- ContentHash: SHA256, SHA1, MD5 (hex output)
- Hash: `combine2`/`3`/`4`, `ofSeq`, `ofArray`, `ofList`
- CollectionComparer: structural equality for byte[], arrays, lists

### ActivePatterns
- Parse: `Int`, `Int64`, `Double`, `Decimal`, `Bool`, `Guid`, `DateTimeOffset`
- String: `NullOrWhiteSpace`, `Empty`, `WhiteSpace`, `StartsWithAny`

### Builders
- `result {}` — synchronous Result pipelines
- `option {}` — Option pipelines (binds Option and ValueOption)
- `taskResult {}` — async Result pipelines (binds Task<Result>, Result, Task)
- `validation {}` — applicative validation with `and!`

### Types
- NonEmptyString: validated non-null/non-empty string
- ApiResponse: `ok`/`error`/`ofResult` wrapper

### Other
- Fable compatible (sources included in nupkg)
- netstandard2.1 target
- XML docs on all public APIs
- Unlicense
