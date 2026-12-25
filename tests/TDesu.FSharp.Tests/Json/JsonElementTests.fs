namespace TDesu.FSharp.Tests

#if NET10_0_OR_GREATER
open System.Text.Json
open NUnit.Framework
open TDesu.FSharp.Json

[<TestFixture>]
type JsonElementTests() =

    let parse (json: string) =
        use document = JsonDocument.Parse json
        document.RootElement.Clone()

    let text name element =
        element
        |> JsonElement.tryProperty name
        |> ValueOption.bind JsonElement.tryString

    // A lone surrogate as a value and, later in the same object, as a property name.
    let hostile = parse """{"bad":"\ud800","\ud800":1,"name":"x","name":"y","n":5}"""

    [<Test>]
    member _.``an unreadable property name does not hide the other properties``() =
        equals (text "name" hostile) (ValueSome "y")
        equals (hostile |> JsonElement.tryProperty "n" |> ValueOption.bind JsonElement.tryInt64) (ValueSome 5L)
        equals (JsonElement.tryProperty "absent" hostile) ValueNone

    [<Test>]
    member _.``a string that cannot be decoded is no string``() = equals (text "bad" hostile) ValueNone

    [<Test>]
    member _.``a value of another kind is ValueNone``() =
        let element =
            parse """{"s":"1","f":1.5,"e":1e3,"big":9223372036854775808,"a":[],"z":null}"""

        let number name =
            element |> JsonElement.tryProperty name |> ValueOption.bind JsonElement.tryInt64

        for name in [ "s"; "f"; "e"; "big"; "a"; "z" ] do
            equals (number name) ValueNone

        equals (text "a" element) ValueNone
        equals (text "z" element) ValueNone
        equals (JsonElement.tryProperty "s" (parse "[1]")) ValueNone
        equals (JsonElement.tryProperty "s" (JsonElement())) ValueNone
        equals (JsonElement.tryString (JsonElement())) ValueNone
        equals (JsonElement.tryInt64 (JsonElement())) ValueNone
#endif
