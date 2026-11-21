module Avalonia.FuncUI.LiveView.Analyzer.Library

open System
open System.Diagnostics
open System.IO
open System.Net.Sockets
open System.Threading
open System.Threading.Channels

open FSharp.Analyzers.SDK
open FSharp.Control

open Avalonia.FuncUI.LiveView
open Avalonia.FuncUI.LiveView.Types
open Avalonia.FuncUI.LiveView.Types.Analyzer
open Avalonia.FuncUI.LiveView.Protocol
open System.Threading.Tasks

type Async with

    static member AwaitValueTask(task: ValueTask<'T>) = task.AsTask() |> Async.AwaitTask

    static member AwaitValueTaskIgnore(task: ValueTask) =
        task.AsTask() |> Async.AwaitTask |> Async.Ignore

type AnalyzerService() =
    let logExn (ex: exn) =
        let ex = ex.GetBaseException()
        let msg = $"{ex.GetType().Name}:{ex.Message}"
        Trace.TraceError(msg)

    let cts = new CancellationTokenSource()

    let channel =
        Channel.CreateUnbounded<Msg>(UnboundedChannelOptions(SingleReader = true, SingleWriter = false))

    let runner =
        task {
            while not cts.IsCancellationRequested do
                try
                    while not (File.Exists Settings.socketPath) do
                        do! Tasks.Task.Delay(1000)

                    use client = Client.create ()

                    for msg in channel.Reader.ReadAllAsync(cts.Token) do
                        do! client.PostAsync msg
                with
                | :? IOException as ex ->
                    logExn ex
                    do! Tasks.Task.Delay(1_000)
                | :? SocketException as ex ->
                    logExn ex
                    do! Tasks.Task.Delay(1_000)
        }

    let mutable isDisposed = false

    let dispose _ =
        if not isDisposed then
            isDisposed <- true

            if
                channel.Writer.TryComplete()
                && not runner.IsCompleted
                && not (runner.Wait(3_000))
            then
                cts.Cancel()

            cts.Dispose()


    interface IAnalyzerService with
        member __.PostAsync ct msg =
            async {
                if File.Exists Settings.socketPath then
                    do! channel.Writer.WriteAsync(msg, ct) |> Async.AwaitValueTaskIgnore
            }

    interface IDisposable with
        member __.Dispose() = dispose ()

module ISourceText =
    open FSharp.Compiler.Text

    let equal (a: ISourceText) (b: ISourceText) =
        let aLineCount = a.GetLineCount()

        aLineCount = b.GetLineCount()
        && Array.init aLineCount id
           |> Array.forall (fun i -> a.GetLineString i = b.GetLineString i)

    let toContentStrings (sourceText: ISourceText) =
        [|
            for i in 0 .. sourceText.GetLineCount() - 1 do
                yield sourceText.GetLineString i
        |]

module Headless =
    open Avalonia
    open Avalonia.Headless
    open Avalonia.Themes.Fluent

    type App() =
        inherit Application()

        override this.Initialize() = this.Styles.Add(FluentTheme())

    let session = HeadlessUnitTestSession.StartNew(typeof<App>)

    do AppDomain.CurrentDomain.ProcessExit.Add(fun _ -> session.Dispose())

module Helper =
    open System.Collections.Concurrent
    open FSharp.Compiler.Text

    let private contentDic = ConcurrentDictionary<string, ISourceText>()
    let private service = new AnalyzerService()
    do AppDomain.CurrentDomain.ProcessExit.Add(fun _ -> (service :> IDisposable).Dispose())

    let tryPostAsync (token: CancellationToken) (fileName: string) (sourceText: ISourceText) =
        async {
            let sourceText =
                match contentDic.TryGetValue(fileName) with
                | true, oldSourceText ->
                    if ISourceText.equal oldSourceText sourceText then
                        None
                    else
                        contentDic.TryUpdate(fileName, sourceText, oldSourceText) |> ignore
                        Some sourceText
                | false, _ ->
                    contentDic.TryAdd(fileName, sourceText) |> ignore
                    Some sourceText

            match sourceText with
            | Some sourceText ->
                do!
                    ISourceText.toContentStrings sourceText
                    |> Msg.create fileName
                    |> (service :> IAnalyzerService).PostAsync token
            | None -> return ()
        }

let private nl = Environment.NewLine

/// Analyzer can hook into IDE editing of F# code.
/// This is used to realize LiveView.
[<EditorAnalyzer "FuncUiAnalyzer">]
let funcUiAnalyzer: EditorContext -> Async<Message list> =
    fun (ctx) ->
        match ctx.CheckFileResults, ctx.TypedTree with
        | Some checkResults, Some typedTree ->
            async {
                let livePreviewFuncs = ResizeArray()
                let errorMessages = ResizeArray()
                let notSuppurtPatternMessages = ResizeArray()

                let! token = Async.CancellationToken

                let hanlder: FuncUIAnalysis.FuncUIAnalysisHander =
                    {
                        OnLivePreviewFunc = fun v vs -> livePreviewFuncs.Add v.FullName
                        OnInvalidLivePreviewFunc =
                            fun v vs ->
                                errorMessages.Add
                                    {
                                        Type = "FuncUi analyzer"
                                        Message = "LivePreview must be unit -> 'a"
                                        Code = "OV001"
                                        Severity = Severity.Error
                                        Range = v.DeclarationLocation
                                        Fixes = []
                                    }
                        OnInvalidStringCall =
                            fun ex range m typeArgs argExprs ->
                                errorMessages.Add
                                    {
                                        Type = "FuncUi analyzer"
                                        Message = $"{ex.GetType().Name}:{ex.Message}"
                                        Code = "OV002"
                                        Severity = Severity.Error
                                        Range = range
                                        Fixes = []
                                    }
                        OnNotSuppurtPattern =
                            fun ex e ->
                                notSuppurtPatternMessages.Add
                                    {
                                        Type = "FuncUi analyzer"
                                        Message = $"FuncUiAnalyzer does not support this pattern.{nl}{ex.Message}"
                                        Code = "OV000"
                                        Severity = Severity.Warning
                                        Range = e.Range
                                        Fixes = []
                                    }
                    }

                do!
                    Headless.session.Dispatch(
                        (fun () -> typedTree.Declarations |> List.iter (FuncUIAnalysis.visitDeclaration hanlder)),
                        token
                    )
                    |> Async.AwaitTask


                if
                    Seq.isEmpty errorMessages
                    && Seq.isEmpty notSuppurtPatternMessages
                    && not (Seq.isEmpty livePreviewFuncs)
                then
                    do! Helper.tryPostAsync token ctx.FileName ctx.SourceText

                return List.distinct [ yield! errorMessages; yield! notSuppurtPatternMessages ]
            }

        | _, _ -> async.Return []