using Microsoft.Extensions.AI;
using OpenAI;
using System.ClientModel;
using System.ClientModel.Primitives;

namespace AIChat;

internal static class ChatClientFactory
{
    public static string Model => AppSettings.Get("Chat:Model", "AICHAT_MODEL", "ModelName") ?? "oc/big-pickle";
    public static Uri Endpoint => new(AppSettings.Get("Chat:Endpoint", "AICHAT_ENDPOINT", "ChatEndpoint") ?? "http://localhost:20128/v1");

    public static IChatClient Create()
    {
        string key = AppSettings.Get("Chat:ApiKey", "AICHAT_API_KEY", "OpenAIKey") ?? "local";
        return
            new OpenAIClient(new ApiKeyCredential(key), new OpenAIClientOptions
            {
                Endpoint = Endpoint,
                RetryPolicy = new ClientRetryPolicy(0),
                NetworkTimeout = GetNetworkTimeout()
            }).GetChatClient(Model).AsIChatClient();
    }

    private static TimeSpan GetNetworkTimeout()
    {
        string value = AppSettings.Get("Chat:NetworkTimeoutSeconds", "AICHAT_NETWORK_TIMEOUT_SECONDS") ?? "60";
        if (!int.TryParse(value, out int seconds) || seconds is < 1 or > 120)
        {
            throw new InvalidOperationException("Chat:NetworkTimeoutSeconds must be between 1 and 120.");
        }

        return TimeSpan.FromSeconds(seconds);
    }
}
