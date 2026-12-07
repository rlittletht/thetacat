using Thetacat.Model;
using Thetacat.Model.Client;

namespace Thetacat.Explorer.UI;

public interface IExplorerCommands
{
    void ApplyTransformationChanges(MediaItem item, Transformations pendingTransforms, Transformations committedTransforms);
}
