using System.Collections.Generic;
using JetBrains.Decompiler.Ast;
using JetBrains.Diagnostics;
using JetBrains.DocumentModel;
using JetBrains.ReSharper.Feature.Services.Daemon;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.CSharp;
using JetBrains.ReSharper.Psi.CSharp.Tree;
using JetBrains.ReSharper.Psi.Tree;
using JetBrains.Util;
using JetBrains.Util.Logging;
using ILoopStatement = JetBrains.ReSharper.Psi.CSharp.Tree.ILoopStatement;

namespace ReSharperPlugin.ResharperPlugin;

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
        bool isSynchronouslyBlocking =
            element.IsAccessedWithResultOrWait() ||
            element.IsAccessedWithGetAwaiterGetResult();

        var severity = isSynchronouslyBlocking ? Severity.ERROR : Severity.WARNING;
        var message = isSynchronouslyBlocking
            ? "Synchronous blocking call (.Result/.Wait()) inside loop – will freeze UI/thread"
            : $"Potentially expensive operation '{resolved.ShortName}' inside loop";

        // var severity = Severity.WARNING;
        // var message =
        //     $"Método de um estuprado '{resolved.ShortName}' dentro de um loop";


        consumer.AddHighlighting(new BlockingCallInLoopHighlighting(element.GetDocumentRange(), message, severity));
    }
}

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
    // 1. Create the Logger instance
    private static readonly ILogger OurLogger = Logger.GetLogger(typeof(InvocationExtensions));

    public static bool IsAccessedWithResultOrWait(this IInvocationExpression invocation)
    {
        // OPTIONAL: Log the text of the code being analyzed to see what's happening
        // invocation.GetText() returns the source code string of that node
        OurLogger.Verbose($"Analyzing: {invocation.GetText()}");

        if (invocation.Parent is not IReferenceExpression refExpr) 
            return false;

        OurLogger.Verbose($"Parent is Reference: {refExpr.NameIdentifier?.Name}");

        if (refExpr.NameIdentifier?.Name == "Result")
        {
            OurLogger.LogMessage(LoggingLevel.WARN, $"Found .Result usage in: {invocation.GetText()}");
            return true;
        }

        if (refExpr.NameIdentifier?.Name == "Wait")
        {
            bool isWaitCall = refExpr.Parent is IInvocationExpression;
            if(isWaitCall)
            {
                OurLogger.LogMessage(LoggingLevel.WARN, $"Found .Wait() usage in: {invocation.GetText()}");
            }
            return isWaitCall;
        }

        return false;
    }

    public static bool IsAccessedWithGetAwaiterGetResult(this IInvocationExpression invocation)
    {
        // You can use .LogMessage(LoggingLevel.WARN, ...) to force it to appear 
        // even if Verbose logging isn't enabled in settings.
        
        if (invocation.Parent is IReferenceExpression { NameIdentifier.Name: "GetAwaiter" } getAwaiterRef &&
            getAwaiterRef.Parent is IInvocationExpression getAwaiterInvoke &&
            getAwaiterInvoke.Parent is IReferenceExpression { NameIdentifier.Name: "GetResult" } getResultRef)
        {
            OurLogger.LogMessage(LoggingLevel.WARN, $"Found .GetAwaiter().GetResult() in: {invocation.GetText()}");
            return true;
        }

        return false;
    }
}