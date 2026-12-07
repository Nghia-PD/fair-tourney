# ADR-003: DI Scopes in Lambda Functions

## Status

Accepted

## Date

2026-12-07

## Context

The Api gets a DI scope for free: ASP.NET Core opens one scope per HTTP request and disposes it when the response ends. Scoped services such as `ApplicationDbContext` and the command handlers therefore live exactly as long as one request.

A Lambda function has no host that does this:

- The Lambda .NET runtime creates the function class once per execution environment. It uses the public parameterless constructor of the class named by the handler string, e.g. `Screenshots::Screenshots.ProcessScreenshotChunkFunction::FunctionHandler` (set in `aws-lambda-tools-defaults.json` and `floci/init/ready.d/04-setup-lambda-function.sh`).
- That constructor builds its own container with the same wiring as the Api:

  ```csharp
  _services = new ServiceCollection()
      .AddApplication()
      .AddInfrastructure(configuration)
      .BuildServiceProvider();
  ```

- Warm invocations reuse the same instance, so the root `ServiceProvider` lives as long as the execution environment. That can be hours and thousands of SQS messages.
- Handlers and `ApplicationDbContext` are registered as Scoped (`Application/DependencyInjection.cs`, `Infrastructure/DependencyInjection.cs`).
- `BuildServiceProvider()` does not validate scopes by default. Resolving a Scoped service from the root provider does not throw. It silently returns an instance that lives as long as the root.

## Decision

In a Lambda function, choose how to get each dependency by how long it should live:

| What it is | Lifetime | How to get it | Example |
|------------|----------|---------------|---------|
| Thread-safe, stateless client or setting | Execution environment | Create once in the function's constructor, keep in a `readonly` field | `_s3`, `_bedrock`, `_modelId`, `_services` in `ProcessScreenshotChunkFunction` |
| Anything holding per-operation state, or depending on something that does | One unit of work | Open a scope, resolve from `scope.ServiceProvider` | `CreateAnalyzeResultCommandHandler`, `IApplicationDbContext` |
| Plain value or data object with no dependencies | Local | `new` | `CreateAnalyzeResultCommand`, the `Screenshot` record |

Rules:

1. Never resolve a Scoped service from the root `_services` provider.
2. Never store a scoped service in a field of the function class.
3. Open the scope with `await using`, so it is disposed even when the work throws.
4. One scope covers one unit of work that should succeed or fail together. Do not share a scope across parallel tasks; each concurrent task opens its own.

### Example: scope per stored result

`ProcessScreenshotChunkFunction.StoreAnalysisAsync` saves one analyze result per screenshot:

```csharp
private async Task<Guid> StoreAnalysisAsync(Guid sessionId, int chunkIndex, ModelVerdict verdict)
{
    await using var scope = _services.CreateAsyncScope();
    var handler = scope.ServiceProvider.GetRequiredService<CreateAnalyzeResultCommandHandler>();
    var command = new CreateAnalyzeResultCommand { /* ... */ };

    return await handler.Handle(command, CancellationToken.None);
}
```

- `CreateAsyncScope()` opens a new scope on the long-lived root provider.
- `GetRequiredService` makes the container build the handler. It reads the handler's constructor `(IValidator<CreateAnalyzeResultCommand>, IApplicationDbContext)`, creates a new `ApplicationDbContext` for this scope and passes both in.
- The command is a plain data object, so it is created with `new`.
- When the method returns or throws, `await using` disposes the scope, which disposes the DbContext and returns its connection to the pool.

Each screenshot is saved independently, so the scope is opened per call. If several handlers later have to share one DbContext or transaction (for example, saving a result and updating the session together), open one scope around all of them instead.

### Example: constructor fields

The S3 and Bedrock clients are thread-safe and expensive to create (HTTP connection pools, credential resolution). They are created once in the constructor and reused by every warm invocation:

```csharp
_s3 = new AmazonS3Client(new AmazonS3Config { /* ... */ });
_bedrock = new AmazonBedrockRuntimeClient();
```

They are created directly instead of through DI because the function is the composition root and nothing else needs them. Move them into the container only if an Application or Infrastructure service starts depending on them.

## Rationale

- **Scope over resolving from the root provider:** an instance resolved from the root lives until the execution environment shuts down. The root also keeps a reference to every disposable it creates, so each call would leak another undisposed DbContext. A single reused DbContext would instead grow its change tracker across invocations, and a failed `SaveChanges` would leave tracked entities that break the next save. DbContext is not thread-safe either.
- **Resolving the handler over `new CreateAnalyzeResultCommandHandler(...)`:** `new` works if the validator and DbContext are resolved from the scope and passed in, but every caller then repeats the handler's dependency list and breaks when it changes. Resolving the handler keeps the Lambda wired exactly like the Api.
- **Scope per unit of work over scope per invocation:** one SQS batch can hold several messages, each with several screenshots. A scope per invocation would keep one DbContext across all of them, so one failure could leave tracked state that affects the rest of the batch. A scope per save isolates them, and opening a scope is cheap because the expensive part (the connection) is pooled.
- **Service locator here only:** calling `GetRequiredService` by hand is normally avoided. It is acceptable in a Lambda function because the function is the composition root and the runtime cannot inject into it.

## Consequences

**Easier:**
- Application handlers run the same way in the Api and in Lambda functions, with no Lambda-specific code in Application or Infrastructure.
- Each unit of work gets a clean DbContext, so failures do not carry over between messages or invocations.
- DbContexts and their connections are always released, even when a step throws.

**Harder:**
- Every Lambda function must remember to open a scope. Nothing enforces it, because the container does not validate scopes. Consider `BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true })` to turn a mistake into an exception.
- Work that must be transactional across several handlers needs the scope to be moved up deliberately.
- Parallel processing inside one invocation needs one scope per concurrent task.
