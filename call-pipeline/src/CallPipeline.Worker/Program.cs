using CallPipeline.Core;
using CallPipeline.Infrastructure;
using CallPipeline.Infrastructure.Queue;
using CallPipeline.Infrastructure.Steps;
using CallPipeline.Infrastructure.Stt;
using CallPipeline.Infrastructure.Extraction;
using CallPipeline.Infrastructure.Crm;
using CallPipeline.Worker;

var builder = Host.CreateApplicationBuilder(args);

var audioRoot = Environment.GetEnvironmentVariable("CALLPIPELINE_AUDIO_ROOT") ?? Directory.GetCurrentDirectory();

builder.Services.AddSingleton(_ => CallPipelineDataSource.FromEnvironment());
builder.Services.AddSingleton<Database>();
builder.Services.AddSingleton<RecordingQueue>();
builder.Services.AddSingleton(RetryPolicy.Default);
builder.Services.AddSingleton<JobRunner>();
builder.Services.AddSingleton<IStepHandler, MaskStep>();

builder.Services.AddSingleton<ISpeechToText>(_ => new ElevenLabsTranscriber(
    new HttpClient { BaseAddress = new Uri("https://api.elevenlabs.io/"), Timeout = TimeSpan.FromMinutes(5) },
    Environment.GetEnvironmentVariable("ELEVENLABS_API_KEY")));
builder.Services.AddSingleton<IStepHandler>(sp => new TranscribeStep(
    sp.GetRequiredService<Database>(), sp.GetRequiredService<ISpeechToText>(), audioRoot));
builder.Services.AddSingleton<ICallAnalyzer>(_ => new GroqCallAnalyzer(
    new HttpClient { BaseAddress = new Uri("https://api.groq.com/"), Timeout = TimeSpan.FromMinutes(1) },
    Environment.GetEnvironmentVariable("GROQ_API_KEY"),
    Environment.GetEnvironmentVariable("GROQ_MODEL") ?? "openai/gpt-oss-120b"));
builder.Services.AddSingleton<IStepHandler, ExtractStep>();
builder.Services.AddSingleton(_ => new CrmClient(new HttpClient
{
    BaseAddress = new Uri(Environment.GetEnvironmentVariable("CRM_BASE_URL") ?? "http://localhost:8080/"),
    Timeout = TimeSpan.FromSeconds(30),
}));
builder.Services.AddSingleton<IStepHandler, CrmStep>();

builder.Services.AddHostedService<Worker>();

await builder.Build().RunAsync();
