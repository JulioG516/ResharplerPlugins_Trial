using System;
using System.Collections.Generic;
using JetBrains.DocumentModel;
using JetBrains.ReSharper.Feature.Services.Daemon;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.CSharp;
using JetBrains.ReSharper.Psi.CSharp.Tree;
using JetBrains.ReSharper.Psi.Tree;
using JetBrains.Util;

namespace ReSharperPlugin.ResharperPlugin;

[ElementProblemAnalyzer(typeof(IInvocationExpression))]
public class BlockingCallInLoopAnalyzer : ElementProblemAnalyzer<IInvocationExpression>
{
    // Limit how deep we look to avoid freezing the IDE (Loop -> Method -> Method -> Blocking)
    private const int MaxRecursionDepth = 2;

    private static readonly HashSet<string> BlockingMethodNames = new()
    {
        // === HTTP CLIENT (System.Net.Http) ===
        // Async HTTP requests - even awaited, they're blocking in tight loops due to network latency
        "GetAsync", // HttpClient.GetAsync(url) - fetches from URL
        "PostAsync", // HttpClient.PostAsync(url, content) - sends POST
        "PutAsync", // HttpClient.PutAsync(url, content) - sends PUT
        "DeleteAsync", // HttpClient.DeleteAsync(url) - sends DELETE
        "SendAsync", // HttpClient.SendAsync(request) - generic HTTP send
        "PatchAsync", // HttpClient.PatchAsync(url, content) - sends PATCH
        "GetStringAsync", // HttpClient.GetStringAsync(url) - fetches and deserializes string
        // Sync HTTP (rare but deadly)
        "Get", "Post", "Put", "Delete", "Send", "Patch", "GetString",

        // === RESTSHARP (RestSharp) ===
        // RestSharp HTTP execution - wraps HttpClient, but still network-blocking
        "Execute", // client.Execute(request) - sync HTTP execution (any method)
        "ExecuteAsync", // client.ExecuteAsync(request) - async HTTP execution
        "ExecuteGet", // client.ExecuteGet(request) - GET-specific sync
        "ExecuteGetAsync", // client.ExecuteGetAsync(request) - GET-specific async
        "ExecutePost", // client.ExecutePost(request) - POST-specific sync
        "ExecutePostAsync", // client.ExecutePost(request) - POST-specific async
        "ExecutePut", // client.ExecutePut(request) - PUT-specific sync
        "ExecutePutAsync", // client.ExecutePut(request) - PUT-specific async
        "ExecuteDelete", // client.ExecuteDelete(request) - DELETE-specific sync
        "ExecuteDeleteAsync", // client.ExecuteDelete(request) - DELETE-specific async

        // === FILE I/O (System.IO) ===
        // Synchronous file reads/writes - disk-blocking
        "ReadAllText", // File.ReadAllText(path) - reads entire file as string
        "WriteAllText", // File.WriteAllText(path, content) - writes string to file
        "ReadAllLines", // File.ReadAllLines(path) - reads file as string array
        "WriteAllLines", // File.WriteAllLines(path, lines) - writes string array to file
        "ReadAllBytes", // File.ReadAllBytes(path) - reads file as byte array
        "WriteAllBytes", // File.WriteAllBytes(path, bytes) - writes byte array to file
        // Async variants (still blocking in loops due to I/O)
        "ReadAllTextAsync", "WriteAllTextAsync", "ReadAllLinesAsync", "WriteAllLinesAsync", "ReadAllBytesAsync",
        "WriteAllBytesAsync",

        // === ENTITY FRAMEWORK CORE (Microsoft.EntityFrameworkCore) ===
        // DbSet/LINQ materialization - executes DB query and blocks on results
        "ToList", // db.Users.ToList() - executes query, loads all to memory
        "ToArray", // db.Users.ToArray() - executes query, loads to array
        "First", // db.Users.First() - executes query, returns first
        "FirstOrDefault", // db.Users.FirstOrDefault() - executes query, returns first or default
        "Single", // db.Users.Single() - executes query, returns exactly one
        "SingleOrDefault", // db.Users.SingleOrDefault() - executes query, returns one or default
        "Count", // db.Users.Count() - executes COUNT query
        "Any", // db.Users.Any() - executes EXISTS query
        // DbContext changes - flushes to DB
        "SaveChanges", // context.SaveChanges() - commits changes to DB
        "SaveChangesAsync", // context.SaveChangesAsync() - async commit

        // === DAPPER ===
        // Database execution/queries - blocks on DB roundtrip
        // "Execute", // connection.Execute(sql) - executes non-query SQL
        "Query", // connection.Query<T>(sql) - executes query, maps to list
        "QuerySingle", // connection.QuerySingle<T>(sql) - executes, returns single
        "QuerySingleOrDefault", // connection.QuerySingleOrDefault<T>(sql) - single or default
        "ExecuteScalar", // connection.ExecuteScalar(sql) - executes, returns scalar

        // === GENERAL / MISC ===
        // Console output - surprisingly blocking in high-volume loops (flushes)
        "WriteLine", // Console.WriteLine(msg) - writes to stdout
        // Thread/Task delays - explicitly blocking
        "Sleep", // Thread.Sleep(ms) - blocks current thread
        "Delay", // Task.Delay(ms) - async delay, but still yields
    };

    private static readonly HashSet<string> BlockingTypes = new()
    {
        // === HTTP CLIENT ===
        "System.Net.Http.HttpClient", // All HTTP operations

        // === RESTSHARP ===
        "RestSharp.RestClient", // Main client for Execute* methods

        // === FILE I/O ===
        "System.IO.File", // Static file ops
        "System.IO.Directory", // Directory enumeration/creation (can be I/O heavy)
        "System.IO.Path", // Path ops (light, but include for completeness)

        // === EF CORE / DB CONTEXTS ===
        // Note: Methods like ToList are on IQueryable (extension), but we catch via method name + type prefix in IsKnownBlocking
        // DbSet types are generic, so we use prefix matching for Microsoft.EntityFrameworkCore

        // === DAPPER ===
        // Dapper methods are extensions on IDbConnection, so catch via method name + prefix

        // === MISC ===
        "System.Console", // Console output
        "System.Threading.Thread", // Thread.Sleep
        "System.Threading.Tasks.Task" // Task.Delay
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
        if (method == null || depth > MaxRecursionDepth) return false;

        try
        {
            var declarations = method.GetDeclarations();
            if (declarations.IsEmpty()) return false;

            foreach (var decl in declarations)
            {
                if (!decl.IsValid()) continue;

                ICSharpTreeNode? body = decl switch
                {
                    ICSharpFunctionDeclaration f => f.Body,
                    ILocalFunctionDeclaration l => l.Body,

                    // LAMBDA: => { ... }  (block body)
                    IAnonymousFunctionExpression anon when anon.HasCodeBody() =>
                        anon.GetCodeBody().BlockBody,

                    // Expression-bodied lambda: x => x.ToString() → no block, skip
                    IAnonymousFunctionExpression => null,

                    _ => null
                };

                if (body == null || !body.IsValid()) continue;

                foreach (var node in body.ThisAndDescendants())
                {
                    if (node is not IInvocationExpression invocation || !invocation.IsValid()) continue;

                    var reference = invocation.Reference;
                    if (reference == null) continue;

                    var resolveResult = reference.Resolve();
                    if (!resolveResult.IsValid() ||
                        resolveResult.DeclaredElement is not IParametersOwner targetMethod) continue;

                    string targetTypeName = "Unknown";
                    try
                    {
                        if (targetMethod is ITypeMember typeMember)
                        {
                            var containingType = typeMember.GetContainingType();
                            targetTypeName = containingType?.GetClrName().FullName ?? "Unknown";
                        }
                    }
                    catch
                    {
                        targetTypeName = "ErrorResolvingType";
                    }

                    if (IsKnownBlocking(targetMethod.ShortName, targetTypeName))
                    {
                        return true;
                    }

                    // Recurse into user code only
                    if (depth < MaxRecursionDepth &&
                        targetMethod.GetDeclarations().Count > 0 &&
                        !targetTypeName.StartsWith("System.") &&
                        !targetTypeName.StartsWith("Microsoft.") &&
                        !targetTypeName.StartsWith("JetBrains.") &&
                        !targetTypeName.StartsWith("<"))
                    {
                        if (ContainsBlockingCallRecursive(targetMethod, depth + 1))
                            return true;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            return false;
        }

        return false;
    }

    private bool IsKnownBlocking(string name, string type)
    {
        // Base check: exact type + method
        if (BlockingMethodNames.Contains(name) && BlockingTypes.Contains(type))
            return true;

        // Prefix matching for libraries with dynamic/generic types
        if (BlockingMethodNames.Contains(name))
        {
            if (type.StartsWith("Microsoft.EntityFrameworkCore") || // EF Core extensions on DbSet/IQueryable
                type.StartsWith("Dapper") || // Dapper extensions on IDbConnection
                type.StartsWith("RestSharp")) // RestSharp client/methods
            {
                return true;
            }
        }

        // File/IO prefix (for any System.IO extensions)
        if (type.StartsWith("System.IO") && BlockingMethodNames.Contains(name))
        {
            return true;
        }

        return false;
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
    public static bool IsAccessedWithResultOrWait(this IInvocationExpression invocation)
    {
        if (invocation.Parent is not IReferenceExpression refExpr)
            return false;

        // Check for .Result
        if (refExpr.NameIdentifier?.Name == "Result")
        {
            return true;
        }

        // Check for .Wait()
        if (refExpr.NameIdentifier?.Name == "Wait")
        {
            // Ensure it's actually called: .Wait() 
            // The Parent of the Reference (.Wait) must be an Invocation (())
            bool isWaitCall = refExpr.Parent is IInvocationExpression;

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
            return true;
        }

        return false;
    }
}