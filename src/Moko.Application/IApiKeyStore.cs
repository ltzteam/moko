namespace Moko.Application;

public interface IApiKeyStore
{
    bool IsConfigured();
    void SaveApiKey(string apiKey);
    void Clear();
}
