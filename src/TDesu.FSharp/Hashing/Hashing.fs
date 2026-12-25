namespace TDesu.FSharp.Hashing

open System
open System.Collections.Generic
open System.Security.Cryptography
open System.Text

/// <namespacedoc>
///   <summary>Hashing utilities: ContentHash (SHA256/SHA1/MD5), Hash.combine, CollectionComparer, EqualityComparer.</summary>
/// </namespacedoc>
/// <summary>
/// Pipeline-friendly hash combining using System.HashCode.
/// </summary>
/// <remarks>
/// <see cref="System.HashCode"/> is seeded per process: the same input hashes to a different code on
/// every run. That is correct for in-memory keys (dictionaries, equality comparers) and nothing here
/// claims otherwise — but never persist a <c>Hash.*</c> result, or compare one captured in a different
/// process. Use <see cref="TDesu.FSharp.Hashing.ContentHash"/> for anything stored or compared across
/// runs; it is stable.
/// </remarks>
[<RequireQualifiedAccess>]
module Hash =
    /// Combines two values into a single hash code.
    /// <param name="a">The first value to combine.</param>
    /// <param name="b">The second value to combine.</param>
    let inline combine2 a b = HashCode.Combine(a, b)

    /// Combines three values into a single hash code.
    /// <param name="a">The first value to combine.</param>
    /// <param name="b">The second value to combine.</param>
    /// <param name="c">The third value to combine.</param>
    let inline combine3 a b c = HashCode.Combine(a, b, c)

    /// Combines four values into a single hash code.
    /// <param name="a">The first value to combine.</param>
    /// <param name="b">The second value to combine.</param>
    /// <param name="c">The third value to combine.</param>
    /// <param name="d">The fourth value to combine.</param>
    let inline combine4 a b c d = HashCode.Combine(a, b, c, d)

    /// Hashes all elements of a sequence. Useful for using collections as dictionary keys.
    /// A null sequence hashes as 0, matching this library's null-collection-is-empty policy.
    /// <param name="xs">The sequence of elements to hash.</param>
    let ofSeq (xs: 'a seq) =
        if isNull (box xs) then
            0
        else
            let mutable hc = HashCode()

            for x in xs do
                hc.Add(x)

            hc.ToHashCode()

    /// Hashes all elements of an array. A null array hashes as 0.
    /// <param name="xs">The array of elements to hash.</param>
    let ofArray (xs: 'a[]) =
        if isNull (box xs) then
            0
        else
            // A dedicated loop rather than routing through ofSeq: indexing an array allocates no
            // enumerator, unlike iterating it through the generic seq path.
            let mutable hc = HashCode()

            for i = 0 to xs.Length - 1 do
                hc.Add(xs[i])

            hc.ToHashCode()

    /// Hashes all elements of a list. A null list hashes as 0.
    /// <param name="xs">The list of elements to hash.</param>
    let inline ofList (xs: 'a list) = ofSeq xs

/// Content hashing helpers (SHA256, SHA1, MD5). Netstandard2.1 compatible.
[<RequireQualifiedAccess>]
module ContentHash =
    let private hexChars = "0123456789abcdef"

    let private toHex (bytes: byte[]) =
        let chars = Array.zeroCreate (bytes.Length * 2)

        for i = 0 to bytes.Length - 1 do
            let b = int bytes[i]
            chars[i * 2] <- hexChars[b >>> 4]
            chars[i * 2 + 1] <- hexChars[b &&& 0xF]

        String(chars)

    /// SHA256 hash of byte array.
    /// <param name="data">The byte array to hash.</param>
    let sha256 (data: byte[]) : byte[] =
        use alg = SHA256.Create()
        alg.ComputeHash(data)

    /// SHA256 hash of a string (UTF-8).
    /// <param name="s">The string to hash.</param>
    let sha256String (s: string) : byte[] = sha256 (Encoding.UTF8.GetBytes s)

    /// SHA256 hash as lowercase hex string.
    /// <param name="s">The string to hash.</param>
    let sha256Hex (s: string) : string = sha256String s |> toHex

    /// SHA256 hash of bytes as lowercase hex string.
    /// <param name="data">The byte array to hash.</param>
    let sha256HexBytes (data: byte[]) : string = sha256 data |> toHex

    /// SHA1 hash of byte array.
    /// <param name="data">The byte array to hash.</param>
    let sha1 (data: byte[]) : byte[] =
        use alg = SHA1.Create()
        alg.ComputeHash(data)

    /// SHA1 hash as lowercase hex string.
    /// <param name="data">The byte array to hash.</param>
    let sha1Hex (data: byte[]) : string = sha1 data |> toHex

    /// MD5 hash of a string (UTF-8) as lowercase hex string.
    /// <param name="s">The string to hash.</param>
    let md5Hex (s: string) : string =
        use alg = MD5.Create()
        alg.ComputeHash(Encoding.UTF8.GetBytes s) |> toHex

    /// MD5 hash of bytes as lowercase hex string.
    /// <param name="data">The byte array to hash.</param>
    let md5HexBytes (data: byte[]) : string =
        use alg = MD5.Create()
        alg.ComputeHash(data) |> toHex

    /// Generic: hash bytes to lowercase hex using any HashAlgorithm.
    /// <param name="alg">The hash algorithm instance to use.</param>
    /// <param name="data">The byte array to hash.</param>
    let hashHex (alg: HashAlgorithm) (data: byte[]) : string = alg.ComputeHash(data) |> toHex

/// IEqualityComparer implementations for using collections as dictionary keys.
[<RequireQualifiedAccess>]
module CollectionComparer =
    /// Equality comparer for byte arrays (structural, not reference).
    let forByteArray () =
        { new IEqualityComparer<byte[]> with
            member _.Equals(a, b) =
                if obj.ReferenceEquals(a, b) then
                    true
                elif isNull a || isNull b then
                    false
                elif a.Length <> b.Length then
                    false
                else
                    let mutable i = 0
                    let mutable eq = true

                    while eq && i < a.Length do
                        if a[i] <> b[i] then
                            eq <- false

                        i <- i + 1

                    eq

            member _.GetHashCode(arr) = Hash.ofArray arr
        }

    /// Equality comparer for generic arrays (structural).
    let forArray<'a when 'a: equality> () =
        let elementComparer = EqualityComparer<'a>.Default

        { new IEqualityComparer<'a[]> with
            member _.Equals(a, b) =
                if obj.ReferenceEquals(a, b) then
                    true
                elif isNull a || isNull b then
                    false
                elif a.Length <> b.Length then
                    false
                else
                    // An index loop against EqualityComparer<'a>.Default, rather than
                    // Array.forall2 (=): the latter allocates the (=) closure it folds with on
                    // every call and goes through F#'s generic equality instead.
                    let mutable i = 0
                    let mutable eq = true

                    while eq && i < a.Length do
                        if not (elementComparer.Equals(a[i], b[i])) then
                            eq <- false

                        i <- i + 1

                    eq

            member _.GetHashCode(arr) = Hash.ofArray arr
        }

    /// Equality comparer for lists (structural — F# lists already have structural equality but not IEqualityComparer).
    let forList<'a when 'a: equality> () =
        // The same element comparer the hash uses; F#'s (=) disagrees with it for arrays and NaN.
        let elementComparer = EqualityComparer<'a>.Default

        { new IEqualityComparer<'a list> with
            member _.Equals(a, b) =
                if obj.ReferenceEquals(a, b) then
                    true
                elif isNull (box a) || isNull (box b) then
                    false
                else
                    let mutable left = a
                    let mutable right = b
                    let mutable eq = true

                    while eq && not left.IsEmpty && not right.IsEmpty do
                        eq <- elementComparer.Equals(left.Head, right.Head)
                        left <- left.Tail
                        right <- right.Tail

                    eq && left.IsEmpty && right.IsEmpty

            member _.GetHashCode(lst) = Hash.ofList lst
        }

/// <summary>
/// Factory for ad hoc <see cref="System.Collections.Generic.IEqualityComparer{T}"/> instances — for
/// when a <see cref="System.Collections.Generic.Dictionary{TKey,TValue}"/>,
/// <see cref="System.Collections.Generic.HashSet{T}"/>, or LINQ overload needs a custom key comparer
/// but a full named type isn't worth declaring.
/// </summary>
[<RequireQualifiedAccess>]
module EqualityComparer =
    /// <summary>
    /// Creates an <see cref="System.Collections.Generic.IEqualityComparer{T}"/> from an explicit
    /// equality function and hash function.
    /// </summary>
    /// <example>
    /// <code>
    /// let ordinalIgnoreCase =
    ///     EqualityComparer.create
    ///         (fun (a: string) b -> String.Equals(a, b, StringComparison.OrdinalIgnoreCase))
    ///         (fun s -> s.ToUpperInvariant().GetHashCode())
    /// let set = HashSet&lt;string&gt;(ordinalIgnoreCase)
    /// </code>
    /// </example>
    /// <param name="equals">The equality function.</param>
    /// <param name="getHashCode">The hash function.</param>
    let create (equals: 'a -> 'a -> bool) (getHashCode: 'a -> int) : IEqualityComparer<'a> =
        { new IEqualityComparer<'a> with
            member _.Equals(x, y) = equals x y
            member _.GetHashCode(obj) = getHashCode obj
        }

    /// <summary>
    /// Creates an <see cref="System.Collections.Generic.IEqualityComparer{T}"/> that compares and
    /// hashes elements by a projected key, using the key's own structural equality and hash code.
    /// </summary>
    /// <example>
    /// <code>
    /// let byId = EqualityComparer.createBy (fun (p: Person) -> p.Id)
    /// let set = HashSet&lt;Person&gt;(byId)
    /// </code>
    /// </example>
    /// <param name="projection">The function extracting the comparison key from an element.</param>
    let createBy<'a, 'b when 'b: equality> (projection: 'a -> 'b) : IEqualityComparer<'a> =
        { new IEqualityComparer<'a> with
            member _.Equals(x, y) = projection x = projection y
            member _.GetHashCode(obj) = hash (projection obj)
        }
