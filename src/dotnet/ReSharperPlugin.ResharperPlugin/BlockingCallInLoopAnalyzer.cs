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
    private static readonly ILogger OurLogger = Logger.GetLogger(typeof(BlockingCallInLoopAnalyzer));

    // Limit how deep we look to avoid freezing the IDE (Loop -> Method -> Method -> Blocking)
    private const int MaxRecursionDepth = 2;

    private static readonly HashSet<string> BlockingMethodNames = new()
    {
        "GetAsync", "PostAsync", "PutAsync", "DeleteAsync", "SendAsync", "PatchAsync",
        "ReadAllText", "ReadAllTextAsync", "WriteAllText", "WriteAllTextAsync",
        "ReadAllLines", "ReadAllLinesAsync", "WriteAllLines", "WriteAllLinesAsync",
        "ReadAllBytes", "ReadAllBytesAsync", "WriteAllBytes", "WriteAllBytesAsync",
        "ToList", "ToArray", "First", "FirstOrDefault", "Single", "SingleOrDefault",
        "Count", "Any", "SaveChanges", "Execute", "Query", "QuerySingle", "ExecuteScalar",
        "WriteLine", "Sleep", "Delay"
    };

    private static readonly HashSet<string> BlockingTypes = new()
    {
        "System.Net.Http.HttpClient",
        "System.IO.File",
        "System.IO.Directory",
        "System.IO.Path",
        "System.Console",
        "System.Threading.Thread",
        "System.Threading.Tasks.Task"
    };

    protected override void Run(IInvocationExpression element, ElementProblemAnalyzerData data,
        IHighlightingConsumer consumer)
    {
        // 1. Are we inside a loop?
        if (element.GetContainingNode<ILoopStatement>(true) == null) return;

        // 2. Resolve the method
        var declaredElement = element.Reference?.Resolve().DeclaredElement;
        if (declaredElement is not IParametersOwner methodEntity) return;

        string methodName = declaredElement.ShortName;
        IType returnType = methodEntity.ReturnType;
        string containingType =
            (declaredElement as ITypeMember)?.GetContainingType()?.GetClrName().FullName ?? "Unknown";

        // --- CHECK A: Direct Blocking API (Console.WriteLine) ---
        if (IsKnownBlocking(methodName, containingType))
        {
            consumer.AddHighlighting(new BlockingCallInLoopHighlighting(
                element.GetDocumentRange(),
                $"Blocking I/O operation '{methodName}' inside loop",
                Severity.WARNING));
            return;
        }

        // --- CHECK B: Async/Task Method (await Test(), Test().Result) ---
        bool isAsyncMethod = IsTaskType(returnType);

        if (isAsyncMethod)
        {
            bool isSyncBlocked = element.IsAccessedWithResultOrWait() ||
                                 element.IsAccessedWithGetAwaiterGetResult();

            if (isSyncBlocked)
            {
                consumer.AddHighlighting(new BlockingCallInLoopHighlighting(
                    element.GetDocumentRange(),
                    $"Synchronous blocking call (.Result/.Wait()) on '{methodName}' inside loop",
                    Severity.ERROR));
            }
            else
            {
                consumer.AddHighlighting(new BlockingCallInLoopHighlighting(
                    element.GetDocumentRange(),
                    $"Async operation '{methodName}' inside loop. Consider batching.",
                    Severity.WARNING));
            }

            return;
        }

        // --- CHECK C: Deep Inspection (NonAsyncTest) ---
        // If it's not known blocking, and not async, it might be a helper function 
        // (void NonAsyncTest()) that hides a blocking call inside it.

        // We only check source code we can see (GetDeclarations). 
        // We don't check external DLLs (declarations will be empty).
        if (ContainsBlockingCallRecursive(methodEntity, 0))
        {
            consumer.AddHighlighting(new BlockingCallInLoopHighlighting(
                element.GetDocumentRange(),
                $"Method '{methodName}' contains hidden blocking calls (transitive check)",
                Severity.WARNING));
        }
    }
    
    private bool ContainsBlockingCallRecursive(IParametersOwner method, int depth)
    {
        if (depth > MaxRecursionDepth) return false;

        var declarations = method.GetDeclarations();
        if (declarations.IsEmpty()) return false;

        foreach (var decl in declarations)
        {
            // TODO: Testar com mais FunctionsDeclarations...
            // if (decl is not ICSharpFunctionDeclaration functionDecl) continue;
            if (decl is not ILocalFunctionDeclaration functionDecl) continue;
            if (functionDecl.Body == null) continue;

            // This is the CORRECT way in 2024.3+
            foreach (var node in functionDecl.Body.ThisAndDescendants())
            {
                if (node is not IInvocationExpression invocation) continue;

                var resolved = invocation.Reference?.Resolve().DeclaredElement;
                if (resolved is not IParametersOwner targetMethod) continue;

                var targetTypeName = (resolved as ITypeMember)?
                    .GetContainingType()?.GetClrName().FullName ?? "";

                // Direct blocking call?
                if (IsKnownBlocking(targetMethod.ShortName, targetTypeName))
                {
                    OurLogger.Verbose($"Found blocking call: {targetMethod.ShortName}");
                    return true;
                }

                // Recurse into user methods (only if they have source)
                if (!targetTypeName.StartsWith("System.") &&
                    !targetTypeName.StartsWith("Microsoft.") &&
                    targetMethod.GetDeclarations().Count > 0 &&
                    depth < MaxRecursionDepth)
                {
                    if (ContainsBlockingCallRecursive(targetMethod, depth + 1))
                        return true;
                }
            }
        }

        return false;
    }
    
    private bool IsKnownBlocking(string name, string type)
    {
        return BlockingMethodNames.Contains(name) &&
               (BlockingTypes.Contains(type) ||
                type.StartsWith("System.IO") ||
                type.StartsWith("Microsoft.EntityFrameworkCore"));
    }

    private bool IsTaskType(IType type)
    {
        if (type == null) return false;
        var clrName = type.GetScalarType()?.GetClrName().FullName;
        return !string.IsNullOrEmpty(clrName) &&
               (clrName.StartsWith("System.Threading.Tasks.Task") ||
                clrName.StartsWith("System.Threading.Tasks.ValueTask"));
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
            if (isWaitCall)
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