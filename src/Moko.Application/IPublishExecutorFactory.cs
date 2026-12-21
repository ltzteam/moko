using Moko.Domain;

namespace Moko.Application;

public interface IPublishExecutorFactory
{
    IPublishTaskRunner Create();
}
