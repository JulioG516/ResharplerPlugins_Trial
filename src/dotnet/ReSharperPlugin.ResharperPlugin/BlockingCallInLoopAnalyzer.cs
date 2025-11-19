using System.Collections.Generic;
using JetBrains.Decompiler.Ast;
using JetBrains.DocumentModel;
using JetBrains.ReSharper.Feature.Services.Daemon;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.CSharp;
using JetBrains.ReSharper.Psi.CSharp.Tree;
using JetBrains.ReSharper.Psi.Tree;
using ILoopStatement = JetBrains.ReSharper.Psi.CSharp.Tree.ILoopStatement;

namespace ReSharperPlugin.ResharperPlugin;

[RegisterConfigurableSeverity(
    BlockingCallInLoopHighlighting.SeverityId,
    null,
    HighlightingGroupIds.CodeSmell,
    Title: "Blocking or I/O operation inside loop",
    Description:
    "Performing blocking I/O, database queries, or HTTP calls inside a loop can severely degrade performance.",
    DefaultSeverity: Severity.WARNING)]
[ConfigurableSeverityHighlighting(
    BlockingCallInLoopHighlighting.SeverityId,
    CSharpLanguage.Name,
    OverlapResolve = OverlapResolveKind.WARNING,
    ToolTipFormatString = "Avoid {0} inside loops – consider batching or moving outside")]
[ElementProblemAnalyzer(typeof(IInvocationExpression))]
public class BlockingCallInLoopAnalyzer : ElementProblemAnalyzer<IInvocationExpression>
{
    private static readonly HashSet<string> BlockingMethodNames = new()
    {
        // HttpClient
        "GetAsync", "PostAsync", "PutAsync", "DeleteAsync", "SendAsync", "PatchAsync",
        // Synchronous File I/O
        "ReadAllText", "ReadAllTextAsync", "WriteAllText", "WriteAllTextAsync",
        "ReadAllLines", "ReadAllLinesAsync", "WriteAllLines", "WriteAllLinesAsync",
        "ReadAllBytes", "ReadAllBytesAsync", "WriteAllBytes", "WriteAllBytesAsync",
        // EF Core / Dapper / general DB
        "ToList", "ToArray", "First", "FirstOrDefault", "Single", "SingleOrDefault",
        "Count", "Any", "SaveChanges", "Execute", "Query", "QuerySingle", "ExecuteScalar",
        // Console
        "WriteLine"
    };

    private static HashSet<string> BlockingTypes = new()
    {
        "System.Net.Http.HttpClient",
        "System.IO.File",
        "System.IO.Directory",
        "System.IO.Path",
        "System.Console"
    };

    protected override void Run(IInvocationExpression element, ElementProblemAnalyzerData data,
        IHighlightingConsumer consumer)
    {
        // 1. Are we inside any kind of loop?
        var loop = element.GetContainingNode<ILoopStatement>(true);
        if (loop == null) return;

        // 2. Is this a known blocking/slow call?
        var resolved = element.Reference?.Resolve().DeclaredElement as IMethod;
        if (resolved == null) return;

        var containingType = resolved.GetContainingType()?.GetClrName().FullName;

        bool isBlockingCall =
            BlockingMethodNames.Contains(resolved.ShortName) &&
            (BlockingTypes.Contains(containingType) ||
             containingType?.StartsWith("Microsoft.EntityFrameworkCore") == true ||
             containingType?.StartsWith("Dapper") == true ||
             resolved.ReturnType.IsTask()); // any async method returning Task/Task<T>

        if (!isBlockingCall) return;

        // 3. Extra bad: using .Result / .Wait() / GetAwaiter().GetResult()
        // bool isSynchronouslyBlocking =
        //     element.IsAccessedWithResultOrWait() ||
        //     element.IsAccessedWithGetAwaiterGetResult();

        // var severity = isSynchronouslyBlocking ? Severity.ERROR : Severity.WARNING;
        // var message = isSynchronouslyBlocking
        //     ? "Synchronous blocking call (.Result/.Wait()) inside loop – will freeze UI/thread"
        //     : $"Potentially expensive operation '{resolved.ShortName}' inside loop";

        var severity = Severity.WARNING;
        var message =
            $"Potentially expensive operation '{resolved.ShortName}' inside loop";


        consumer.AddHighlighting(new BlockingCallInLoopHighlighting(element.GetDocumentRange(), message, severity));
    }
}

public class BlockingCallInLoopHighlighting : IHighlighting
{
    public const string SeverityId = "BlockingCallInLoopWarning";

    public BlockingCallInLoopHighlighting(DocumentRange range, string message, Severity severity = Severity.WARNING)
    {
        Range = range;
        Message = message;
        Severity = severity;
    }

    public DocumentRange Range { get; }
    public string Message { get; }
    public Severity Severity { get; }

    public DocumentRange CalculateRange() => Range;
    public string ToolTip => Message;
    public string ErrorStripeToolTip => Message;
    public bool IsValid() => true;
}

// Extension helpers
public static class InvocationExtensions
{
    public static bool IsAccessedWithResultOrWait(this IInvocationExpression invocation)
    {
        var parent = invocation.Parent;
        return parent is IMethodDeclaration memberAccess &&
               (memberAccess.NameIdentifier?.Name == "Result" ||
                memberAccess.NameIdentifier?.Name == "Wait");
    }

    public static bool IsAccessedWithGetAwaiterGetResult(this IInvocationExpression invocation)
    {
        if (invocation.Parent is IInvocationExpression getResult &&
            getResult.InvokedExpression is IMethodDeclaration { NameIdentifier.Name: "GetResult" } &&
            getResult.Parent is IMethodDeclaration awaiter &&
            awaiter.NameIdentifier?.Name == "GetAwaiter")
            return true;

        return false;
    }
}