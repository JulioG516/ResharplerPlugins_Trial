using System.Collections.Generic;
using JetBrains.Diagnostics;
using JetBrains.DocumentModel;
using JetBrains.ReSharper.Feature.Services.Daemon;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.CSharp;
using JetBrains.ReSharper.Psi.CSharp.Tree;
using JetBrains.ReSharper.Psi.Tree;
using JetBrains.Util;
using JetBrains.Util.Logging;

namespace ReSharperPlugin.ResharperPlugin;

[ElementProblemAnalyzer(typeof(IInvocationExpression))]
public class BlockingCallInLoopAnalyzer : ElementProblemAnalyzer<IInvocationExpression>
{
    // Logger for debugging
    private static readonly ILogger OurLogger = Logger.GetLogger(typeof(BlockingCallInLoopAnalyzer));

    private static readonly HashSet<string> BlockingMethodNames = new()
    {
        // HttpClient
        "GetAsync", "PostAsync", "PutAsync", "DeleteAsync", "SendAsync", "PatchAsync",
        // File I/O
        "ReadAllText", "ReadAllTextAsync", "WriteAllText", "WriteAllTextAsync",
        "ReadAllLines", "ReadAllLinesAsync", "WriteAllLines", "WriteAllLinesAsync",
        "ReadAllBytes", "ReadAllBytesAsync", "WriteAllBytes", "WriteAllBytesAsync",
        // DB
        "ToList", "ToArray", "First", "FirstOrDefault", "Single", "SingleOrDefault",
        "Count", "Any", "SaveChanges", "Execute", "Query", "QuerySingle", "ExecuteScalar",
        // Console
        "WriteLine"
    };

    private static readonly HashSet<string> BlockingTypes = new()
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
        // DEBUG: Log that we visited a node (comment out if too noisy)
        OurLogger.Verbose($"Visiting: {element.GetText()}");

        // 1. Are we inside a loop?
        if (element.GetContainingNode<ILoopStatement>(true) == null) 
            return;

        // 2. Resolve the method/function being called
        // CHANGED: We use IParametersOwner to catch both Class Methods and Local Functions
        var declaredElement = element.Reference?.Resolve().DeclaredElement;

        if (declaredElement == null)
        {
            OurLogger.LogMessage(LoggingLevel.WARN, $"Could not resolve: {element.GetText()}");
            return;
        }

        if (declaredElement is not IParametersOwner methodEntity)
        {
            // It might be a delegate or property access, ignore
            return;
        }

        // 3. Gather info
        string methodName = declaredElement.ShortName;
        IType returnType = methodEntity.ReturnType;
        
        // Get containing type (might be null for Local Functions)
        string containingType = (declaredElement as ITypeMember)?.GetContainingType()?.GetClrName().FullName ?? "Unknown";

        OurLogger.LogMessage(LoggingLevel.WARN, 
            $"Analyzing Loop Call: '{methodName}' | Type: {containingType} | Return: {returnType?.GetPresentableName(element.Language)}");

        // --- CHECK A: Is it a Hardcoded Synchronous Blocking Method? ---
        bool isKnownBlockingApi =
            BlockingMethodNames.Contains(methodName) &&
            (BlockingTypes.Contains(containingType) ||
             containingType.StartsWith("System.IO") ||
             containingType.StartsWith("Microsoft.EntityFrameworkCore"));

        // --- CHECK B: Is it an Async/Task-based method? ---
        bool isAsyncMethod = IsTaskType(returnType);

        // Log the detection
        if(isKnownBlockingApi) OurLogger.LogMessage(LoggingLevel.WARN, $"-> Detected as Known Blocking API: {methodName}");
        if(isAsyncMethod) OurLogger.LogMessage(LoggingLevel.WARN, $"-> Detected as Task-Returning Async: {methodName}");

        if (!isKnownBlockingApi && !isAsyncMethod) 
            return;

        // --- CHECK C: How is it being used? (.Result / .Wait) ---
        bool isSyncBlocked = element.IsAccessedWithResultOrWait() ||
                             element.IsAccessedWithGetAwaiterGetResult();

        if (isSyncBlocked)
        {
            OurLogger.LogMessage(LoggingLevel.WARN, $"-> ERROR: Synchronous Block Detected on {methodName}");
            consumer.AddHighlighting(new BlockingCallInLoopHighlighting(
                element.GetDocumentRange(),
                $"Synchronous blocking call (.Result/.Wait()) on '{methodName}' inside loop",
                Severity.ERROR));
        }
        else if (isKnownBlockingApi)
        {
            consumer.AddHighlighting(new BlockingCallInLoopHighlighting(
                element.GetDocumentRange(),
                $"Blocking I/O operation '{methodName}' inside loop",
                Severity.WARNING));
        }
        else if (isAsyncMethod)
        {
            // Warn about await inside loop
            consumer.AddHighlighting(new BlockingCallInLoopHighlighting(
                element.GetDocumentRange(),
                $"Async operation '{methodName}' inside loop. Consider batching (Task.WhenAll).",
                Severity.WARNING));
        }
    }

    // Helper to check for Task, Task<T>, ValueTask
    private bool IsTaskType(IType type)
    {
        if (type == null) return false;
        
        // GetScalarType() handles "Task<string>" -> "Task"
        var scalar = type.GetScalarType(); 
        var clrName = scalar?.GetClrName().FullName;

        // Debug logging for types
        // OurLogger.LogMessage(LoggingLevel.VERBOSE, $"Checking Type: {clrName}");

        if (string.IsNullOrEmpty(clrName)) return false;

        return clrName.StartsWith("System.Threading.Tasks.Task") ||
               clrName.StartsWith("System.Threading.Tasks.ValueTask");
    }
}

// ---------------------------------------------------------
// HIGHLIGHTING DEFINITION
// ---------------------------------------------------------
[RegisterConfigurableSeverity(
    BlockingCallInLoopHighlighting.SeverityId,
    null,
    HighlightingGroupIds.CodeSmell,
    Title: "Blocking or I/O operation inside loop",
    Description: "Performing blocking I/O inside a loop degrades performance.",
    DefaultSeverity: Severity.WARNING)]
[ConfigurableSeverityHighlighting(
    BlockingCallInLoopHighlighting.SeverityId,
    CSharpLanguage.Name,
    OverlapResolve = OverlapResolveKind.WARNING,
    ToolTipFormatString = "{0}")]
public class BlockingCallInLoopHighlighting : IHighlighting
{
    public const string SeverityId = "BlockingCallInLoopWarning";

    public BlockingCallInLoopHighlighting(DocumentRange range, string message, Severity severity)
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

// ---------------------------------------------------------
// EXTENSION METHODS
// ---------------------------------------------------------
public static class InvocationExtensions
{
    private static readonly ILogger OurLogger = Logger.GetLogger(typeof(InvocationExtensions));

    public static bool IsAccessedWithResultOrWait(this IInvocationExpression invocation)
    {
        if (invocation.Parent is not IReferenceExpression refExpr) 
            return false;

        // Check for .Result
        if (refExpr.NameIdentifier?.Name == "Result")
        {
            OurLogger.LogMessage(LoggingLevel.WARN, $"-> Found .Result on {invocation.GetText()}");
            return true;
        }

        // Check for .Wait()
        if (refExpr.NameIdentifier?.Name == "Wait")
        {
            // Ensure it's actually called: .Wait() 
            // The Parent of the Reference (.Wait) must be an Invocation (())
            bool isWaitCall = refExpr.Parent is IInvocationExpression;
            if(isWaitCall) 
                OurLogger.LogMessage(LoggingLevel.WARN, $"-> Found .Wait() on {invocation.GetText()}");
            
            return isWaitCall;
        }

        return false;
    }

    public static bool IsAccessedWithGetAwaiterGetResult(this IInvocationExpression invocation)
    {
        // Check structure: Method().GetAwaiter().GetResult()
        if (invocation.Parent is IReferenceExpression { NameIdentifier.Name: "GetAwaiter" } getAwaiterRef &&
            getAwaiterRef.Parent is IInvocationExpression getAwaiterInvoke &&
            getAwaiterInvoke.Parent is IReferenceExpression { NameIdentifier.Name: "GetResult" } getResultRef)
        {
            OurLogger.LogMessage(LoggingLevel.WARN, $"-> Found .GetAwaiter().GetResult() on {invocation.GetText()}");
            return true;
        }
        return false;
    }
}