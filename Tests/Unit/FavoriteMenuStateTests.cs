using System;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// A favorite changed in the Favorites window flips the tile's menu item in the NPC view.
/// </summary>
public class FavoriteMenuStateTests
{
    private static readonly FormKey Npc = new(ModKey.FromFileName("Faces.esp"), 0x801);

    [Fact]
    public void NpcsViewTile_FollowsFavoritesChangedInTheFavoritesWindow()
    {
        var settings = new Settings();
        settings.FavoriteFaces.Add((Npc, "Alpha Faces"));
        var tile = Reflect.Uninitialized<VM_NpcsMenuMugshot>();
        Reflect.SetField(tile, "_settings", settings);
        Reflect.SetField(tile, "<SourceNpcFormKey>k__BackingField", Npc);
        Reflect.SetField(tile, "<ModName>k__BackingField", "Alpha Faces");
        tile.IsFavorite = true;

        using (tile.ListenForFavoriteChanges())
        {
            settings.FavoriteFaces.Remove((Npc, "Alpha Faces"));
            VM_FavoriteFaces.NotifyFavoritesChanged();
            tile.IsFavorite.Should().BeFalse("the menu must offer 'Add to Favorites' again");

            settings.FavoriteFaces.Add((Npc, "Alpha Faces"));
            VM_FavoriteFaces.NotifyFavoritesChanged();
            tile.IsFavorite.Should().BeTrue();
        }
    }
}
