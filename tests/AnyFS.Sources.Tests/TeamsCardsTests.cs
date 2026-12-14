using System.Text.Json;
using AnyFS.Sources.Teams;

namespace AnyFS.Sources.Tests;

/// <summary>A Teams message's cards as Markdown (spec 7.9): each kind an app, a bot or a connector posts, as a quoted block.</summary>
[TestClass]
public class TeamsCardsTests
{
    private static string? Render(string contentType, string json, string? app = null)
    {
        using var doc = JsonDocument.Parse(json);
        return TeamsCards.Render(contentType, doc.RootElement, app);
    }

    [TestMethod]
    public void AnAdaptiveCardShowsItsTextFactsImagesAndActionsInOrderAndNotItsInputs()
    {
        var card = Render("application/vnd.microsoft.card.adaptive", """
            {"type":"AdaptiveCard","version":"1.5","body":[
              {"type":"TextBlock","text":"Build 42","size":"extraLarge","weight":"bolder"},
              {"type":"TextBlock","text":"Finished  in\n3 minutes","wrap":true},
              {"type":"ColumnSet","columns":[
                {"type":"Column","items":[{"type":"Image","url":"https://example.com/ok.png","altText":"Passed"}]},
                {"type":"Column","items":[{"type":"RichTextBlock","inlines":["By ",{"type":"TextRun","text":"Jane Doe","weight":"bolder"}]}]}]},
              {"type":"Container","items":[{"type":"FactSet","facts":[{"title":"Status:","value":"Green"},{"title":"Tests","value":"1,204"},{"value":"no title"}]}]},
              {"type":"Input.Text","id":"comment","placeholder":"Add a comment"},
              {"type":"Table","rows":[{"type":"TableRow","cells":[{"type":"TableCell","items":[{"type":"TextBlock","text":"In a table"}]}]}]},
              {"type":"ActionSet","actions":[{"type":"Action.Submit","title":"Approve"}]}],
             "actions":[{"type":"Action.OpenUrl","title":"Open the build","url":"https://example.com/builds/42"},
                        {"type":"Action.OpenUrl","title":"Run it","url":"javascript:alert(1)"},
                        {"type":"Action.ShowCard","title":"More","card":{"type":"AdaptiveCard","body":[{"type":"TextBlock","text":"The details"}]}}]}
            """, "Builds");
        Assert.AreEqual(string.Join('\n',
            "> *Card from Builds:*",
            ">",
            "> **Build 42**",
            ">",
            "> Finished in",
            "> 3 minutes",
            ">",
            "> ![Passed](<https://example.com/ok.png>)",
            ">",
            "> By Jane Doe",
            ">",
            "> - **Status**: Green",
            "> - **Tests**: 1,204",
            "> - no title",
            ">",
            "> In a table",
            ">",
            "> [Approve]",
            ">",
            "> [Open the build](<https://example.com/builds/42>)",
            ">",
            "> [Run it]",
            ">",
            "> [More]",
            ">",
            "> The details"), card);
    }

    [TestMethod]
    public void AConnectorCardShowsItsTitleSectionsFactsAndActions()
    {
        var card = Render("application/vnd.microsoft.teams.card.o365connector", """
            {"@type":"MessageCard","summary":"A build finished","title":"Build 42 passed","text":"On <b>main</b>",
             "sections":[{"activityTitle":"Jane Doe pushed","activitySubtitle":"to main","facts":[{"name":"Commit","value":"abc123"}],"text":"All green.",
                          "potentialAction":[{"@type":"OpenUri","name":"View the commit","targets":[{"os":"default","uri":"https://example.com/c/abc123"}]}]}],
             "potentialAction":[{"@type":"ActionCard","name":"Comment"}]}
            """);
        Assert.AreEqual(string.Join('\n',
            "> *Card:*",
            ">",
            "> **Build 42 passed**",
            ">",
            "> On **main**",
            ">",
            "> Jane Doe pushed",
            ">",
            "> to main",
            ">",
            "> All green.",
            ">",
            "> - **Commit**: abc123",
            ">",
            "> [View the commit](<https://example.com/c/abc123>)",
            ">",
            "> [Comment]"), card);
    }

    [TestMethod]
    public void AHeroCardShowsItsTitleTextAndButtonsAndACardOfNoKnownShapeSaysItIsThere()
    {
        Assert.AreEqual("> *Card:*\n>\n> **Hello**\n>\n> *From the bot*\n>\n> Plain text\n>\n> ![image](<https://example.com/a.png>)\n>\n> [Docs](<https://example.com/docs>)\n>\n> [Say hi]",
            Render("application/vnd.microsoft.card.hero", """
                {"title":"Hello","subtitle":"From the bot","text":"Plain text","images":[{"url":"https://example.com/a.png"}],
                 "buttons":[{"type":"openUrl","title":"Docs","value":"https://example.com/docs"},{"type":"imBack","title":"Say hi","value":"hi"}]}
                """));

        // nothing it can tell of: said to be there, by its kind
        Assert.AreEqual("> *Card (signin).*", Render("application/vnd.microsoft.card.signin", "{}"));
        Assert.AreEqual("> *Card from Polls.*", Render("", """{"type":"AdaptiveCard","body":[{"type":"Input.ChoiceSet","id":"vote"}]}""", "Polls"));
    }

    [TestMethod]
    public void AMessagesCardsAreItsPropertysAndACardMessagesOwnAndABannerIsItsHeadline()
    {
        static (IReadOnlyList<string> Cards, string? Banner) Of(string properties, string type = "RichText/Html", string? content = null)
        {
            using var doc = JsonDocument.Parse(properties);
            return TeamsCards.Of(doc.RootElement, type, content);
        }

        // as the sandbox keeps a card posted with a message: a JSON string of the list, the card an object in it
        var (cards, banner) = Of("""{"cards":"[{\"appId\":\"x\",\"cardClientId\":\"c1\",\"content\":{\"type\":\"AdaptiveCard\",\"body\":[{\"text\":\"Seeded card\",\"type\":\"TextBlock\"}]},\"contentType\":\"application/vnd.microsoft.card.adaptive\"}]"}""");
        CollectionAssert.AreEqual(new[] { "> *Card:*\n>\n> Seeded card" }, cards.ToArray());
        Assert.IsNull(banner);

        // an announcement's banner is the post's headline, and no card to show; a card's content held as a string
        (cards, banner) = Of("""
            {"cards":[{"appId":"announcement-card","contentType":"application/vnd.microsoft.teams.messaging-announcementBanner","content":{"title":" Town  hall ","cardImageType":"colorTheme"}},
                      {"appName":"Polly","contentType":"application/vnd.microsoft.card.thumbnail","content":"{\"title\":\"A poll\"}"}]}
            """);
        Assert.AreEqual("Town hall", banner);
        CollectionAssert.AreEqual(new[] { "> *Card from Polly:*\n>\n> **A poll**" }, cards.ToArray());

        // a card message carries its own, base64 in its markup
        var swift = Convert.ToBase64String("""{"type":"message/card","attachments":[{"contentType":"application/vnd.microsoft.card.hero","content":{"title":"From a bot"}}]}"""u8.ToArray());
        (cards, _) = Of("{}", "RichText/Media_Card", $"<URIObject type=\"SWIFT.1\" url_thumbnail=\"\"><Swift b64=\"{swift}\"/><Description/></URIObject>");
        CollectionAssert.AreEqual(new[] { "> *Card:*\n>\n> **From a bot**" }, cards.ToArray());

        // none, and what is no card at all
        Assert.AreEqual(0, Of("{}").Cards.Count);
        Assert.AreEqual(0, Of("""{"cards":"not json"}""").Cards.Count);
        Assert.AreEqual(0, Of("{}", "RichText/Media_Card", "<URIObject><Swift b64=\"!!!\"/></URIObject>").Cards.Count);
    }
}
