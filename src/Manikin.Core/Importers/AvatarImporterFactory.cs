using Manikin.Core.Models;

namespace Manikin.Core.Importers;

public interface IAvatarImporter
{
    bool CanImport(string path);
    AvatarScene Import(string path);
}

public sealed class AvatarImporterFactory
{
    private readonly ManikinBakedImporter _bakedImporter = new();
    private readonly UnityAutoBakeService _unityAutoBake = new();

    public AvatarScene Import(string path, string? entryId = null, IProgress<string>? progress = null, bool forceRebake = false)
    {
        if (_bakedImporter.CanImport(path))
            return _bakedImporter.Import(path);

        if (UnityAutoBakeService.IsUnityProjectDirectory(path))
            return _unityAutoBake.ImportUnityProject(path, entryId, progress: progress, forceRebake: forceRebake);

        throw new NotSupportedException(
            $"Unsupported avatar input: '{path}'. Supported: .manikin, .manikin.zip, or a Unity project directory (auto-baked via Unity + VRCSDK).");
    }
}
