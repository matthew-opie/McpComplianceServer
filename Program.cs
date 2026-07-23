using Amazon.DynamoDBv2;
using Amazon.Lambda.AspNetCoreServer.Hosting;
using ClientOnboardingLambda.Services;
using McpComplianceServer;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAWSLambdaHosting(LambdaEventSource.HttpApi);

var config = AppConfig.Load();
builder.Services.AddSingleton(config);
builder.Services.AddSingleton(_ => new DynamoDbRepository(new AmazonDynamoDBClient(), config.DynamoDbTableName));
builder.Services.AddSingleton<McpSessionStore>();
builder.Services.AddSingleton<ComplianceToolService>();
builder.Services.AddSingleton<McpProtocolHandler>();

var app = builder.Build();
app.MapMcpEndpoints(config);
app.Run();
