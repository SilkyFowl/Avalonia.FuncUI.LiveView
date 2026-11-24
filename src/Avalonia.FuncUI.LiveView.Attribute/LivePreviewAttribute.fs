namespace Avalonia.FuncUI.LiveView

open System

[<AttributeUsage(AttributeTargets.Method ||| AttributeTargets.Property)>]
type LivePreviewAttribute() =
    inherit Attribute()