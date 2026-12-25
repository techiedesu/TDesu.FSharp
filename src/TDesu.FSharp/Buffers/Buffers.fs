namespace TDesu.FSharp.Buffers

open System
open System.Buffers
open TDesu.FSharp

/// <namespacedoc>
///   <summary>Buffer utilities: Bytes (xor, concat, constantTimeEquals), ArrayPool helpers.</summary>
/// </namespacedoc>
[<RequireQualifiedAccess>]
module Bytes =

    /// XORs two byte arrays at given offsets into a destination array.
    /// <param name="a">The first source byte array.</param>
    /// <param name="aOff">The offset into the first source array.</param>
    /// <param name="b">The second source byte array.</param>
    /// <param name="bOff">The offset into the second source array.</param>
    /// <param name="dst">The destination byte array.</param>
    /// <param name="dstOff">The offset into the destination array.</param>
    /// <param name="len">The number of bytes to XOR.</param>
    let inline xorBlock (a: byte[]) (aOff: int) (b: byte[]) (bOff: int) (dst: byte[]) (dstOff: int) (len: int) =
        for i = 0 to len - 1 do
            dst[dstOff + i] <- a[aOff + i] ^^^ b[bOff + i]

    /// <summary>
    /// XORs two byte arrays element-wise, returning a new array of the same length.
    /// </summary>
    /// <exception cref="System.ArgumentException">When <paramref name="a"/> and <paramref name="b"/> have different lengths.</exception>
    /// <param name="a">The first byte array.</param>
    /// <param name="b">The second byte array.</param>
    let xor (a: byte[]) (b: byte[]) =
        Guard.isTrue "b" "a and b must have the same length." (a.Length = b.Length)
        let result = Array.zeroCreate a.Length

        for i = 0 to a.Length - 1 do
            result[i] <- a[i] ^^^ b[i]

        result

    /// XORs b into a in-place (mutates a).
    /// <param name="a">The target byte array to mutate.</param>
    /// <param name="aOff">The offset into the target array.</param>
    /// <param name="b">The source byte array to XOR from.</param>
    /// <param name="bOff">The offset into the source array.</param>
    /// <param name="len">The number of bytes to XOR.</param>
    let xorInPlace (a: byte[]) (aOff: int) (b: byte[]) (bOff: int) (len: int) =
        for i = 0 to len - 1 do
            a[aOff + i] <- a[aOff + i] ^^^ b[bOff + i]

    /// Concatenates two byte arrays using BlockCopy (faster than Array.append for bytes).
    /// <param name="a">The first byte array.</param>
    /// <param name="b">The second byte array.</param>
    let concat2 (a: byte[]) (b: byte[]) : byte[] =
        let al = a.Length
        let bl = b.Length
        let result: byte[] = Array.zeroCreate (al + bl)

        if al > 0 then
            Buffer.BlockCopy(a, 0, result, 0, al)

        if bl > 0 then
            Buffer.BlockCopy(b, 0, result, al, bl)

        result

    /// Concatenates three byte arrays without intermediate allocations.
    /// <param name="a">The first byte array.</param>
    /// <param name="b">The second byte array.</param>
    /// <param name="c">The third byte array.</param>
    let concat3 (a: byte[]) (b: byte[]) (c: byte[]) =
        let result = Array.zeroCreate (a.Length + b.Length + c.Length)
        Buffer.BlockCopy(a, 0, result, 0, a.Length)
        Buffer.BlockCopy(b, 0, result, a.Length, b.Length)
        Buffer.BlockCopy(c, 0, result, a.Length + b.Length, c.Length)
        result

    /// Concatenates four byte arrays without intermediate allocations.
    /// <param name="a">The first byte array.</param>
    /// <param name="b">The second byte array.</param>
    /// <param name="c">The third byte array.</param>
    /// <param name="d">The fourth byte array.</param>
    let concat4 (a: byte[]) (b: byte[]) (c: byte[]) (d: byte[]) =
        let total = a.Length + b.Length + c.Length + d.Length
        let result = Array.zeroCreate total
        let mutable off = 0
        Buffer.BlockCopy(a, 0, result, off, a.Length)
        off <- off + a.Length
        Buffer.BlockCopy(b, 0, result, off, b.Length)
        off <- off + b.Length
        Buffer.BlockCopy(c, 0, result, off, c.Length)
        off <- off + c.Length
        Buffer.BlockCopy(d, 0, result, off, d.Length)
        result

    /// Copies a slice of a byte array using BlockCopy.
    /// <param name="source">The source byte array to slice from.</param>
    /// <param name="offset">The starting offset in the source array.</param>
    /// <param name="length">The number of bytes to copy.</param>
    let slice (source: byte[]) (offset: int) (length: int) =
        let result = Array.zeroCreate length
        Buffer.BlockCopy(source, offset, result, 0, length)
        result

    /// Copies source bytes into destination at the given offset.
    /// <param name="src">The source byte array.</param>
    /// <param name="srcOff">The offset into the source array.</param>
    /// <param name="dst">The destination byte array.</param>
    /// <param name="dstOff">The offset into the destination array.</param>
    /// <param name="len">The number of bytes to copy.</param>
    let inline copyTo (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) =
        Buffer.BlockCopy(src, srcOff, dst, dstOff, len)

    /// Fills a byte array region with a constant value.
    /// <param name="value">The byte value to fill with.</param>
    /// <param name="offset">The starting offset in the array.</param>
    /// <param name="length">The number of bytes to fill.</param>
    /// <param name="arr">The target byte array.</param>
    let inline fill (value: byte) (offset: int) (length: int) (arr: byte[]) = Array.Fill(arr, value, offset, length)

    /// Returns true if two byte array regions are equal.
    /// <param name="a">The first byte array.</param>
    /// <param name="aOff">The offset into the first array.</param>
    /// <param name="b">The second byte array.</param>
    /// <param name="bOff">The offset into the second array.</param>
    /// <param name="len">The number of bytes to compare.</param>
    /// <exception cref="System.ArgumentOutOfRangeException">When <paramref name="len"/> is negative.</exception>
    let regionEquals (a: byte[]) (aOff: int) (b: byte[]) (bOff: int) (len: int) =
        Guard.notNegative (nameof len) len
        let mutable i = 0
        let mutable equal = true

        while equal && i < len do
            if a[aOff + i] <> b[bOff + i] then
                equal <- false

            i <- i + 1

        equal

    /// <summary>
    /// Constant-time byte array comparison (timing-safe for crypto).
    /// Both arrays must be the same length; returns false immediately if lengths differ.
    /// Safe for HMAC verification where output lengths are fixed and known.
    /// </summary>
    /// <remarks>
    /// Delegates to <see cref="System.Security.Cryptography.CryptographicOperations.FixedTimeEquals"/>,
    /// which carries <c>[MethodImplOptions.NoOptimization]</c> specifically to stop the JIT from
    /// reintroducing input-dependent timing through a future optimization or vectorization pass —
    /// a guarantee a hand-written loop in this module cannot give itself. A null array is equal
    /// to nothing, not even another null or an empty array: a missing secret must never compare
    /// equal to an empty one.
    /// </remarks>
    /// <param name="a">The first byte array.</param>
    /// <param name="b">The second byte array.</param>
    let constantTimeEquals (a: byte[]) (b: byte[]) =
        not (isNull a)
        && not (isNull b)
        && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            ReadOnlySpan<byte>(a),
            ReadOnlySpan<byte>(b)
        )

/// <summary>
/// Scoped use of <see cref="System.Buffers.ArrayPool{T}.Shared"/> buffers.
/// </summary>
/// <remarks>
/// The scoped functions return the buffer as soon as <c>f</c> returns. An <c>f</c> that returns a task returns it
/// at its first incomplete await, so the buffer goes back to the pool while the I/O still uses it and another
/// renter can overwrite it. For asynchronous work rent with <c>ArrayPool.rentBytes</c> and return the buffer
/// yourself, in a <c>finally</c> inside the task.
/// </remarks>
[<RequireQualifiedAccess>]
module ArrayPool =

    /// <summary>
    /// Rents a byte buffer, applies <paramref name="f"/>, then returns the buffer to the pool
    /// without clearing it — the next renter of this size class can see whatever bytes
    /// <paramref name="f"/> left behind. Use <see cref="useBytesClearing"/> for key material or
    /// other sensitive data.
    /// </summary>
    /// <remarks>
    /// The array <paramref name="f"/> receives is only <i>at least</i> <paramref name="minLength"/>
    /// long — <see cref="System.Buffers.ArrayPool{T}"/> rounds up to its own bucket sizes — and
    /// every byte beyond what <paramref name="f"/> itself writes is whatever a previous renter
    /// left there, not zeroed.
    /// </remarks>
    /// <param name="minLength">The minimum length of the rented buffer.</param>
    /// <param name="f">The function to apply to the rented buffer.</param>
    let inline useBytes (minLength: int) ([<InlineIfLambda>] f: byte[] -> 'R) : 'R =
        let arr = ArrayPool<byte>.Shared.Rent(minLength)

        try
            f arr
        finally
            ArrayPool<byte>.Shared.Return(arr)

    /// <summary>
    /// Rents a byte buffer, applies <paramref name="f"/>, then returns the buffer to the pool
    /// <b>cleared</b> — every byte is zeroed before the array goes back to the pool, so the next
    /// renter cannot observe what <paramref name="f"/> wrote. Costs the zeroing pass that
    /// <see cref="useBytes"/> skips; reach for it when the buffer may have held key material or
    /// other data that must not survive into the next caller.
    /// </summary>
    /// <remarks>
    /// The array <paramref name="f"/> receives is only <i>at least</i> <paramref name="minLength"/>
    /// long, the same as <see cref="useBytes"/>.
    /// </remarks>
    /// <param name="minLength">The minimum length of the rented buffer.</param>
    /// <param name="f">The function to apply to the rented buffer.</param>
    let inline useBytesClearing (minLength: int) ([<InlineIfLambda>] f: byte[] -> 'R) : 'R =
        let arr = ArrayPool<byte>.Shared.Rent(minLength)

        try
            f arr
        finally
            ArrayPool<byte>.Shared.Return(arr, true)

    /// <summary>
    /// Rents a typed buffer from the shared pool, applies <paramref name="f"/>, then returns the
    /// buffer without clearing it. Use <see cref="usePooledClearing"/> for sensitive data.
    /// </summary>
    /// <remarks>
    /// The array <paramref name="f"/> receives is only <i>at least</i> <paramref name="minLength"/>
    /// long, and every element beyond what <paramref name="f"/> itself writes is whatever a
    /// previous renter left there.
    /// </remarks>
    /// <param name="minLength">The minimum length of the rented buffer.</param>
    /// <param name="f">The function to apply to the rented buffer.</param>
    let inline usePooled<'T, 'R> (minLength: int) ([<InlineIfLambda>] f: 'T[] -> 'R) : 'R =
        let arr = ArrayPool<'T>.Shared.Rent(minLength)

        try
            f arr
        finally
            ArrayPool<'T>.Shared.Return(arr)

    /// <summary>
    /// Rents a typed buffer from the shared pool, applies <paramref name="f"/>, then returns the
    /// buffer <b>cleared</b> — see <see cref="useBytesClearing"/> for why that matters.
    /// </summary>
    /// <param name="minLength">The minimum length of the rented buffer.</param>
    /// <param name="f">The function to apply to the rented buffer.</param>
    let inline usePooledClearing<'T, 'R> (minLength: int) ([<InlineIfLambda>] f: 'T[] -> 'R) : 'R =
        let arr = ArrayPool<'T>.Shared.Rent(minLength)

        try
            f arr
        finally
            ArrayPool<'T>.Shared.Return(arr, true)

    /// <summary>
    /// Rents a byte buffer from the shared pool. The returned array's length is only
    /// <i>at least</i> <paramref name="minLength"/>, and its contents are whatever a previous
    /// renter left behind — nothing zeroes it on the way out.
    /// </summary>
    /// <param name="minLength">The minimum length of the rented buffer.</param>
    let inline rentBytes (minLength: int) = ArrayPool<byte>.Shared.Rent(minLength)

    /// Returns a byte buffer to the shared pool without clearing it. Use
    /// <see cref="returnBytesClearing"/> for key material or other sensitive data.
    /// <param name="arr">The byte array to return to the pool.</param>
    let inline returnBytes (arr: byte[]) = ArrayPool<byte>.Shared.Return(arr)

    /// Returns a byte buffer to the shared pool, zeroing it first so the next renter cannot
    /// observe its previous contents.
    /// <param name="arr">The byte array to return to the pool.</param>
    let inline returnBytesClearing (arr: byte[]) =
        ArrayPool<byte>.Shared.Return(arr, true)

    /// <summary>
    /// Rents a buffer, copies data into it, applies <paramref name="f"/>, then returns the buffer
    /// without clearing it. Use <see cref="withCopyClearing"/> for sensitive data.
    /// </summary>
    /// <param name="data">The source byte array to copy from.</param>
    /// <param name="offset">The starting offset in the source array.</param>
    /// <param name="length">The number of bytes to copy.</param>
    /// <param name="f">The function to apply to the copied buffer.</param>
    let inline withCopy (data: byte[]) (offset: int) (length: int) ([<InlineIfLambda>] f: byte[] -> 'R) : 'R =
        let arr = ArrayPool<byte>.Shared.Rent(length)

        try
            Buffer.BlockCopy(data, offset, arr, 0, length)
            f arr
        finally
            ArrayPool<byte>.Shared.Return(arr)

    /// <summary>
    /// Rents a buffer, copies data into it, applies <paramref name="f"/>, then returns the buffer
    /// <b>cleared</b> — see <see cref="useBytesClearing"/> for why that matters.
    /// </summary>
    /// <param name="data">The source byte array to copy from.</param>
    /// <param name="offset">The starting offset in the source array.</param>
    /// <param name="length">The number of bytes to copy.</param>
    /// <param name="f">The function to apply to the copied buffer.</param>
    let inline withCopyClearing (data: byte[]) (offset: int) (length: int) ([<InlineIfLambda>] f: byte[] -> 'R) : 'R =
        let arr = ArrayPool<byte>.Shared.Rent(length)

        try
            Buffer.BlockCopy(data, offset, arr, 0, length)
            f arr
        finally
            ArrayPool<byte>.Shared.Return(arr, true)
