using Amazon.BedrockRuntime;
using Amazon.Lambda.Core;
using Amazon.Lambda.SQSEvents;
using Amazon.Runtime;
using Amazon.S3;
using Application;
using Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;


// Assembly attribute to enable the Lambda function's JSON input to be converted into a .NET class.
[assembly: LambdaSerializer(typeof(Amazon.Lambda.Serialization.SystemTextJson.DefaultLambdaJsonSerializer))]

namespace Screenshots;

/// <summary>
/// Setup and orchestration. Pure parsing is in ProcessScreenshotChunkFunction.Parsing.cs;
/// the S3, Bedrock and database calls are in ProcessScreenshotChunkFunction.Infrastructure.cs.
/// </summary>
public partial class ProcessScreenshotChunkFunction
{
    private readonly IAmazonS3 _s3;
    private readonly IAmazonBedrockRuntime _bedrock;
    private readonly string _modelId;
    private readonly ServiceProvider _services;

    /// <summary>
    /// Used by Lambda to construct the instance, once per execution environment, so warm invocations reuse the clients.
    /// Credentials and region come from the Lambda environment.
    /// </summary>
    public ProcessScreenshotChunkFunction()
    {
        var usesEmulator = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AWS_ENDPOINT_URL"));

        _s3 = new AmazonS3Client(new AmazonS3Config
        {
            // A service-name host such as http://floci:4566 cannot serve virtual-hosted bucket URLs.
            ForcePathStyle = usesEmulator,
            // Emulators such as Floci may not support the SDK's default checksum headers.
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED
        });
        _bedrock = new AmazonBedrockRuntimeClient();
        _modelId = Environment.GetEnvironmentVariable("BEDROCK_MODEL_ID")
            ?? throw new InvalidOperationException("BEDROCK_MODEL_ID is not set.");

        // Same Application/Infrastructure wiring as the Api; settings such as ConnectionStrings__DefaultConnection come from env vars.
        var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        _services = new ServiceCollection()
            .AddApplication()
            .AddInfrastructure(configuration)
            .BuildServiceProvider();
    }

    /// <summary>
    /// Handles a batch of SQS messages. An exception returns the message to the queue for a retry.
    /// </summary>
    public async Task FunctionHandler(SQSEvent evnt, ILambdaContext context)
    {
        foreach (var message in evnt.Records)
        {
            await ProcessMessageAsync(message, context);
        }
    }

    /// <summary>
    /// Orchestrates one SQS message: read the S3 objects, then download, analyse, parse and store each screenshot.
    /// Any failure is logged and rethrown so the message is retried (and eventually dead-lettered).
    /// </summary>
    private async Task ProcessMessageAsync(SQSEvent.SQSMessage message, ILambdaContext context)
    {
        string? key = null;
        try
        {
            context.Logger.LogInformation(message.Body);

            var objects = ReadS3Objects(message.Body);
            if (objects is null)
            {
                context.Logger.LogInformation($"Skipped message without Records: {message.Body}");
                return;
            }

            foreach (var (bucket, objectKey) in objects)
            {
                key = objectKey;
                if (!TryParseScreenshotKey(key, out var sessionId, out var chunkIndex))
                {
                    context.Logger.LogWarning($"Skipped object with unexpected key: {key}");
                    continue;
                }

                using var screenshot = await DownloadScreenshotAsync(bucket, key);
                var reply = await AnalyseScreenshotAsync(screenshot, key, context);
                var verdict = ParseVerdict(reply, key);
                var id = await StoreAnalysisAsync(sessionId, chunkIndex, verdict);

                context.Logger.LogInformation($"Stored analyze result {id} for {key}");
            }
        }
        catch (Exception e)
        {
            context.Logger.LogError($"Failed to process message {message.MessageId} (key: {key ?? "n/a"}): {e}");
            throw;
        }
    }
}
