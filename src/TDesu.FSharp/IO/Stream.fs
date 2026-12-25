namespace TDesu.FSharp.IO

open TDesu.FSharp

open System

open System.IO
open System.Threading
open System.Threading.Tasks

/// <summary>
/// Bounded stream copy and read utilities.
/// </summary>
[<RequireQualifiedAccess>]
module Stream =
    /// <summary>
    /// The outcome of <see cref="copyUpTo"/> and <c>readUpTo</c> when the source produced more bytes than the
    /// configured limit.
    /// </summary>
    type MaxBytesExceeded = {
        /// The configured maximum number of bytes <see cref="copyUpTo"/> was allowed to read.
        MaxBytes: int64
        /// The number of bytes actually written to the destination (or buffer) before the limit was hit.
        BytesWritten: int64
    }

    /// <summary>
    /// Copies <paramref name="source"/> into <paramref name="destination"/>, stopping and returning
    /// <c>Error</c> instead of throwing once more than <paramref name="maxBytes"/> would be read from
    /// <paramref name="source"/>. The chunk that would push the total over the limit is discarded
    /// rather than partially written, so <paramref name="destination"/> never receives more than
    /// <paramref name="maxBytes"/> bytes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Rents a buffer of at least 81920 bytes from <see cref="System.Buffers.ArrayPool{T}.Shared"/> —
    /// the pool may return a larger array — always returned in a <c>finally</c>, cleared, so that bodies
    /// holding tokens do not stay in the shared pool, including when
    /// <paramref name="cancellationToken"/> cancels the copy or either stream throws. Each read is
    /// windowed to at most <c>maxBytes - written + 1</c> bytes regardless of the rented array's actual
    /// length, so a small <paramref name="maxBytes"/> cannot drain a large chunk from
    /// <paramref name="source"/> before the limit is noticed. Neither <paramref name="source"/> nor
    /// <paramref name="destination"/> is disposed by this function; the caller owns both. The repo's
    /// own <c>ArrayPool</c> helpers in <c>Buffers.fs</c> are not used here: <c>Buffers.fs</c> compiles
    /// after this file in <c>TDesu.FSharp.fsproj</c>, so this module cannot reference it.
    /// </para>
    /// <para>
    /// Deviates from the usual "null collection is empty" policy: a null stream cannot stand in for an
    /// empty one without silently changing where bytes go (a null <paramref name="destination"/> would
    /// silently discard writes), so a null <paramref name="source"/> or <paramref name="destination"/>
    /// is treated like a null function argument — a programmer error that throws immediately, before
    /// any I/O or task is started.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// match! request.Body |> Stream.copyUpTo (10L * 1024L * 1024L) buffer ct with
    /// | Ok bytesWritten -> ...
    /// | Error e -> failwithf "payload too large: wrote %d of %d allowed bytes" e.BytesWritten e.MaxBytes
    /// </code>
    /// </example>
    /// <exception cref="System.ArgumentNullException">When <paramref name="source"/> or <paramref name="destination"/> is null.</exception>
    /// <exception cref="System.ArgumentOutOfRangeException">When <paramref name="maxBytes"/> is negative.</exception>
    /// <param name="maxBytes">The maximum number of bytes allowed to be read from <paramref name="source"/>.</param>
    /// <param name="destination">The stream to write to. Not disposed by this function.</param>
    /// <param name="cancellationToken">Token observed on every read and write.</param>
    /// <param name="source">The stream to read from. Not disposed by this function.</param>
    let copyUpTo
        (maxBytes: int64)
        (destination: Stream)
        (cancellationToken: CancellationToken)
        (source: Stream)
        : Task<Result<int64, MaxBytesExceeded>> =
        if isNull source then
            nullArg (nameof source)

        if isNull destination then
            nullArg (nameof destination)

        Guard.notNegative (nameof maxBytes) maxBytes

        task {
            let buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(81920)

            try
                let mutable written = 0L
                let mutable exceeded = false
                let mutable reading = true

                while reading do
                    let remaining = maxBytes - written

                    let room =
                        if remaining >= int64 buffer.Length then
                            buffer.Length
                        else
                            int remaining + 1

                    let! bytesRead = source.ReadAsync(Memory(buffer, 0, room), cancellationToken)

                    if bytesRead = 0 then
                        reading <- false
                    elif written + int64 bytesRead > maxBytes then
                        exceeded <- true
                        reading <- false
                    else
                        do! destination.WriteAsync(ReadOnlyMemory(buffer, 0, bytesRead), cancellationToken)
                        written <- written + int64 bytesRead

                return
                    if exceeded then
                        Error {
                            MaxBytes = maxBytes
                            BytesWritten = written
                        }
                    else
                        Ok written
            finally
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer, true)
        }

    /// <summary>
    /// Reads the rest of <paramref name="source"/> into an array, returning <c>Error</c> once it holds more than
    /// <paramref name="maxBytes"/> bytes. For HTTP bodies and files whose declared length cannot be trusted.
    /// </summary>
    /// <remarks>
    /// Reads as <see cref="copyUpTo"/> does. A seekable source that already reports more than
    /// <paramref name="maxBytes"/> remaining is rejected without being read. A reported length only sizes the first
    /// buffer, up to 1 MiB, which then grows with the data. A limit above the largest array (2147483591 bytes) is
    /// lowered to it, and <c>Error</c> then reports that value. The caller keeps ownership of the source.
    /// </remarks>
    /// <exception cref="System.ArgumentNullException">When <paramref name="source"/> is null.</exception>
    /// <exception cref="System.ArgumentOutOfRangeException">When <paramref name="maxBytes"/> is negative.</exception>
    /// <param name="maxBytes">The maximum number of bytes to accept.</param>
    /// <param name="cancellationToken">Token observed on every read.</param>
    /// <param name="source">The stream to read from.</param>
    let readUpTo
        (maxBytes: int64)
        (cancellationToken: CancellationToken)
        (source: Stream)
        : Task<Result<byte[], MaxBytesExceeded>> =
        if isNull source then
            nullArg (nameof source)

        Guard.notNegative (nameof maxBytes) maxBytes

        // Array.MaxLength, which netstandard2.1 does not have.
        let maxBytes = min maxBytes 2147483591L

        task {
            let remaining =
                if source.CanSeek then
                    source.Length - source.Position
                else
                    0L

            if remaining > maxBytes then
                return
                    Error {
                        MaxBytes = maxBytes
                        BytesWritten = 0L
                    }
            else
                // Length is only the source's claim, so it never sizes a large allocation.
                let capacity = int (max 0L (min remaining (1024L * 1024L)))

                use buffer = new MemoryStream(capacity)

                match! copyUpTo maxBytes buffer cancellationToken source with
                | Error exceeded -> return Error exceeded
                | Ok _ ->
                    return
                        Ok(
                            if buffer.Length = int64 buffer.Capacity then
                                buffer.GetBuffer()
                            else
                                buffer.ToArray()
                        )
        }
