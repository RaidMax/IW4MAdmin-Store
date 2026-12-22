using IW4MAdmin.Store.Services;

namespace IW4MAdmin.Store.Tests;

public class SearchTests
{
    private static readonly CatalogEntry[] Plugins =
    [
        New("Vote Manager", "Xerxes", "Lets players vote for the next map or to kick someone"),
        New("Dynamic Map Reservoir", "Xerxes", "Changes the map rotation based on the player count"),
        New("Yet Another Discord Bridge", "Xerxes", "Shows your servers in Discord", "discord,chat"),
        New("VPN Detection+", "Zwambro", "Kicks players who hide behind a proxy", "security"),
        New("Evasion Helper", "Amos", "Scores connecting players against your banned clusters", "security,bans"),
        New("Zombie Stats Premium", "Amos", "Zombie stats", "stats"),
        New("Credify", "Amos", "Credits players can earn and gamble", description: "Includes a shop and a lottery")
    ];

    private static CatalogEntry New(string name, string author, string summary, string tags = "", string description = "") =>
        new(0, name, name, author, author, summary, description, tags, "1", 0, false);

    [Theory]
    [InlineData("vote manager", "Vote Manager")]
    [InlineData("VOTING", "Vote Manager")]
    [InlineData("votemanager", "Vote Manager")]
    [InlineData("vote mangaer", "Vote Manager")]
    [InlineData("discrod bot", "Yet Another Discord Bridge")]
    [InlineData("a plugin for discord", "Yet Another Discord Bridge")]
    [InlineData("vpn blocker", "VPN Detection+")]
    [InlineData("ban evaders", "Evasion Helper")]
    [InlineData("statistics", "Zombie Stats Premium")]
    [InlineData("zomb", "Zombie Stats Premium")]
    [InlineData("map rotation", "Dynamic Map Reservoir")]
    [InlineData("lottery", "Credify")]
    [InlineData("lotery", "Credify")] // description
    [InlineData("gambel", "Credify")] // summary
    [InlineData("caht", "Yet Another Discord Bridge")] // tag
    [InlineData("zwambro", "VPN Detection+")]
    public void Vague_or_misspelled_terms_find_the_right_plugin_first(string query, string expected) =>
        Assert.Equal(expected, PluginSearch.Find(Plugins, query).FirstOrDefault()?.Name);

    [Theory]
    [InlineData("weather")]
    [InlineData("note")]
    [InlineData("!?")]
    [InlineData("   ")]
    public void Unrelated_terms_find_nothing(string query) => Assert.Empty(PluginSearch.Find(Plugins, query));

    [Fact]
    public void Tags_and_authors_find_everything_they_belong_to()
    {
        Assert.Equal(["Evasion Helper", "VPN Detection+"], PluginSearch.Find(Plugins, "security").Select(p => p.Name).Order());
        Assert.Equal(3, PluginSearch.Find(Plugins, "amos").Count);
    }
}
