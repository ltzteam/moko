namespace Moko.Application;

public interface IExternalUrlOpener
{
    Task OpenAsync(string url);
}
