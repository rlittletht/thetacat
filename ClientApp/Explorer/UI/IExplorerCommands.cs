using Thetacat.Model;

namespace Thetacat.Explorer.UI;

public interface IExplorerCommands
{
    void ApplyGammaCorrection(MediaItem item, double? gamma);
}
