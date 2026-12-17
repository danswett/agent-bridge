using AgentBridge.FeedbackDispatch;
using AgentBridge.FeedbackInbox;
using Azure.Identity;
using Azure.Security.KeyVault.Keys.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// Settings (no secrets): DISPATCH_APP_ID, DISPATCH_INSTALLATION_ID, DISPATCH_KEY_ID (the Key Vault key's URI), AZURE_CLIENT_ID
// (the user-assigned identity it runs as). The App key never leaves Key Vault: the identity may only sign with it.
var host = new HostBuilder()
    .ConfigureFunctionsWorkerDefaults()
    .ConfigureServices(services => services.AddSingleton(_ =>
    {
        var settings = DispatchSettings.Read(Environment.GetEnvironmentVariable);
        var crypto = new CryptographyClient(settings.KeyId, new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(settings.ClientId)));
        return new GitHubWorkflowDispatch(settings.AppId, settings.InstallationId,
            async (digest, ct) => (await crypto.SignAsync(SignatureAlgorithm.RS256, digest, ct)).Signature);
    }))
    .Build();
host.Run();
