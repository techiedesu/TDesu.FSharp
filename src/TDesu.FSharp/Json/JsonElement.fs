namespace TDesu.FSharp.Json

open System
open System.Text.Json

/// <summary>
/// Readers for JSON received from others, which answer <c>ValueNone</c> where the <c>System.Text.Json</c> "Try"
/// methods throw: a value of another kind, or text that cannot be a .NET string, such as an escaped lone
/// surrogate.
/// </summary>
/// <remarks>
/// .NET 10 build only: on <c>netstandard2.1</c> <c>System.Text.Json</c> is a package the library does not depend on.
/// </remarks>
/// <namespacedoc>
///   <summary>Reading untrusted JSON (.NET 10 build only).</summary>
/// </namespacedoc>
[<RequireQualifiedAccess>]
module JsonElement =

    // TryGetProperty unescapes the names it passes over, so one unreadable name fails the lookup of the others.
    let private findAmongUnreadable (name: string) (element: System.Text.Json.JsonElement) =
        let mutable found = ValueNone

        for property in element.EnumerateObject() do
            try
                // The last duplicate wins, as with TryGetProperty.
                if property.NameEquals name then
                    found <- ValueSome property.Value
            with :? InvalidOperationException ->
                ()

        found

    /// <summary>The value of the property <paramref name="name"/>.</summary>
    /// <returns><c>ValueNone</c> when <paramref name="element"/> is not an object or has no such property.</returns>
    /// <param name="name">The property name.</param>
    /// <param name="element">The object to read.</param>
    let tryProperty (name: string) (element: System.Text.Json.JsonElement) : System.Text.Json.JsonElement voption =
        if element.ValueKind <> JsonValueKind.Object then
            ValueNone
        else
            try
                match element.TryGetProperty name with
                | true, value -> ValueSome value
                | _ -> ValueNone
            with :? InvalidOperationException ->
                findAmongUnreadable name element

    /// <summary>The text of a JSON string.</summary>
    /// <returns><c>ValueNone</c> for any other kind, and for a string that cannot be decoded.</returns>
    /// <param name="element">The value to read.</param>
    let tryString (element: System.Text.Json.JsonElement) : string voption =
        if element.ValueKind <> JsonValueKind.String then
            ValueNone
        else
            try
                match element.GetString() with
                | null -> ValueNone
                | text -> ValueSome text
            with :? InvalidOperationException ->
                ValueNone

    /// <summary>A JSON number that is an integer within <c>Int64</c>.</summary>
    /// <returns><c>ValueNone</c> for any other kind, and for a number with a fraction, an exponent or out of range.</returns>
    /// <param name="element">The value to read.</param>
    let tryInt64 (element: System.Text.Json.JsonElement) : int64 voption =
        if element.ValueKind <> JsonValueKind.Number then
            ValueNone
        else
            match element.TryGetInt64() with
            | true, number -> ValueSome number
            | _ -> ValueNone
