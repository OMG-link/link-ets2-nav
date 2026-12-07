using LinkEts2Nav.Core;

namespace LinkEts2Nav.Map;

internal sealed class AssociationGeometryMismatch(bool camera, string message) : NavigationContractException(message)
{
    internal bool Camera { get; } = camera;
}
