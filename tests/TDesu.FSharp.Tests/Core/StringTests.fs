namespace TDesu.FSharp.Tests

open NUnit.Framework
open TDesu.FSharp

[<TestFixture>]
type StringTests() =

    [<Test>]
    member _.``countOccurrences counts substrings``() =
        equals ("abcabc" |> String.countOccurrences "abc") 2
        equals ("hello" |> String.countOccurrences "xyz") 0
        equals ("" |> String.countOccurrences "a") 0

    [<Test>]
    member _.``startsWithAny matches any prefix``() =
        isTrue (String.startsWithAny [| "foo"; "bar" |] "foobar")
        isTrue (String.startsWithAny [| "foo"; "bar" |] "baz" |> not)

    [<Test>]
    member _.``truncate limits string length``() =
        equals (String.truncate 5 "hello world") "hello"
        equals (String.truncate 100 "short") "short"
        equals (String.truncate 5 null) null

    [<Test>]
    member _.``truncate backs off one position instead of cutting a surrogate pair in half``() =
        // "ab\U0001F600cd": a(0) b(1) high-surrogate(2) low-surrogate(3) c(4) d(5) in UTF-16 units.
        equals (String.truncate 3 "ab\U0001F600cd") "ab"
        equals (String.truncate 4 "ab\U0001F600cd") "ab\U0001F600"
        equals (String.truncate 2 "ab\U0001F600cd") "ab"

    [<Test>]
    member _.``tryUtf8ByteCountV counts every encoded width``() =
        equals (String.tryUtf8ByteCountV "") (ValueSome 0)
        // 1, 2, 2, 3, 3 and 4 bytes, at the boundaries between widths
        equals (String.tryUtf8ByteCountV "\u007F\u0080\u07FF\u0800\uFFFF\U0001F600") (ValueSome 15)

    [<Test>]
    member _.``tryUtf8ByteCountV refuses null and unpaired surrogates``() =
        equals (String.tryUtf8ByteCountV null) ValueNone
        // Built from code units: the compiler replaces a lone surrogate in a string literal with U+FFFD.
        let high, low = char 0xD83D, char 0xDE00

        for units in [ [| 'a'; high |]; [| high; 'a' |]; [| low; high |] ] do
            equals (String.tryUtf8ByteCountV (System.String units)) ValueNone

    [<Test>]
    member _.``toOption returns None for blank strings``() =
        isNone (String.toOption null)
        isNone (String.toOption "")
        isNone (String.toOption "  ")
        isSome "hello" (String.toOption "hello")
