using System.Text.Json.Nodes;

namespace PocketHub.Pc.Tests;

public class ApolloHooksTests
{
    private const string Exe = @"C:\Users\me\AppData\Local\Programs\PocketHub PC\PocketHubPc.exe";

    [Fact]
    public void Adds_both_lists_to_an_empty_config()
    {
        var result = ApolloHooks.Install("", Exe);
        Assert.True(ApolloHooks.IsInstalled(result, Exe));

        var values = ApolloHooks.Read(result);
        var prep = JsonNode.Parse(values["global_prep_cmd"])!.AsArray();
        var hook = Assert.Single(prep)!;
        Assert.Equal($"\"{Exe}\" --apollo-hook start", (string?)hook["do"]);
        Assert.Equal($"\"{Exe}\" --apollo-hook stop", (string?)hook["undo"]);
        Assert.False((bool)hook["elevated"]!);
        var state = Assert.Single(JsonNode.Parse(values["global_state_cmd"])!.AsArray())!;
        Assert.Equal($"\"{Exe}\" --apollo-hook resume", (string?)state["do"]);
        Assert.Equal($"\"{Exe}\" --apollo-hook pause", (string?)state["undo"]);
    }

    [Fact]
    public void Keeps_other_settings_and_commands()
    {
        var config = "sunshine_name = GAMING-PC\r\n# a comment = here\r\nglobal_prep_cmd = [{\"do\":\"other.exe on\",\"undo\":\"other.exe off\",\"elevated\":true}]\r\nport = 47989\r\n";
        var result = ApolloHooks.Install(config, Exe);

        Assert.Contains("sunshine_name = GAMING-PC\r\n", result);
        Assert.Contains("# a comment = here\r\n", result);
        Assert.Contains("port = 47989\r\n", result);
        Assert.EndsWith("\r\n", result);
        var prep = JsonNode.Parse(ApolloHooks.Read(result)["global_prep_cmd"])!.AsArray();
        Assert.Equal(2, prep.Count);
        Assert.Equal("other.exe on", (string?)prep[0]!["do"]);
        Assert.True(ApolloHooks.IsInstalled(result, Exe));
    }

    [Fact]
    public void Installing_twice_or_after_a_move_keeps_one_hook()
    {
        var once = ApolloHooks.Install("", @"C:\old\PocketHubPc.exe");
        var moved = ApolloHooks.Install(ApolloHooks.Install(once, Exe), Exe);
        Assert.Single(JsonNode.Parse(ApolloHooks.Read(moved)["global_prep_cmd"])!.AsArray());
        Assert.True(ApolloHooks.IsInstalled(moved, Exe));
        Assert.False(ApolloHooks.IsInstalled(moved, @"C:\old\PocketHubPc.exe"));
    }

    [Fact]
    public void Uninstall_removes_only_ours()
    {
        var config = "global_prep_cmd = [{\"do\":\"other.exe on\",\"undo\":\"\",\"elevated\":false}]\n";
        var result = ApolloHooks.Uninstall(ApolloHooks.Install(config, Exe));
        var prep = JsonNode.Parse(ApolloHooks.Read(result)["global_prep_cmd"])!.AsArray();
        Assert.Equal("other.exe on", (string?)Assert.Single(prep)!["do"]);
        Assert.Equal("[]", ApolloHooks.Read(result)["global_state_cmd"]);
    }

    [Fact]
    public void Refuses_a_list_it_cannot_read()
    {
        Assert.ThrowsAny<Exception>(() => ApolloHooks.Install("global_prep_cmd = not json\n", Exe));
    }
}
