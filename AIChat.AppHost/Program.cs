var builder = DistributedApplication.CreateBuilder(args);

// Internal shared token for AIChat <-> MediaAudioService (leave empty or set via User Secrets / env Parameters:media-audio-token).
var mediaAudioToken = builder.AddParameter("media-audio-token", secret: true);

int mediaAudioReplicas = int.TryParse(
    builder.Configuration["MediaAudio:Replicas"], out int configuredReplicas) && configuredReplicas > 0
    ? configuredReplicas
    : 1;

var mediaAudio = builder.AddDotnetProject("media-audio", "../services/MediaAudioService/MediaAudioService.csproj")
    .WithHttpEndpoint(port: 5080, name: "http")
    .WithHttpHealthCheck("/health")
    .WithReplicas(mediaAudioReplicas)
    .WithEnvironment("AICHAT_MEDIA_AUDIO_TOKEN", mediaAudioToken);

builder.AddDotnetProject("aichat", "../AIChat/AIChat.csproj")
    .WithHttpEndpoint(port: 5074, name: "http")
    .WithHttpHealthCheck("/health")
    .WithReference(mediaAudio)
    .WaitFor(mediaAudio)
    .WithEnvironment("AICHAT_MEDIA_AUDIO_URL", mediaAudio.GetEndpoint("http"))
    .WithEnvironment("AICHAT_MEDIA_AUDIO_TOKEN", mediaAudioToken)
    .WithEnvironment("AICHAT_SERVE_STATIC", "true");

builder.Build().Run();
