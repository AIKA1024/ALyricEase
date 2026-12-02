using Avalonia.Controls.Templates;
using ALyricEase.ViewModels;

namespace ALyricEase.Controls;

public sealed class AlbumGrid : CardGrid
{
    public AlbumGrid()
    {
        Classes.Add("albums");
        CardTemplate = new FuncDataTemplate<AlbumCardViewModel>((_, _) => new AlbumCard());
    }
}
