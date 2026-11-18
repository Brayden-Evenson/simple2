using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Simple2.Client.Pages;
using Simple2.Contracts;

namespace Simple2.Client.Tests;

public sealed class ChatComponentTests
{
    [Fact]
    public async Task Saved_answers_and_source_snapshots_are_encoded_plain_text_without_admin_calls()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync();
        var conversation = Fixtures.Conversation(1, "Question <not markup>");
        ui.Http.Conversations.Add(conversation);
        var content = "An answer\n<script>alert('not executed')</script>";
        var excerpt = "A source\n<img src=x onerror=alert(1)>";
        ui.Http.Messages[conversation.Id] = [Fixtures.Message(1, content: "Question"), Fixtures.Message(2, content: content, sources: [new(1, Guid.NewGuid(), "Deleted <document>", excerpt)])];
        var cut = ui.Render<Chat>(p => p.Add(x => x.Id, conversation.Id));
        Assert.Equal(content, cut.Find(".message-assistant .message-text").TextContent);
        Assert.Equal(excerpt, cut.Find(".source-excerpt").TextContent);
        Assert.Equal("0", cut.Find(".source-excerpt").GetAttribute("tabindex"));
        Assert.Equal("0", cut.Find("[aria-label='Conversation messages']").GetAttribute("tabindex"));
        Assert.Empty(cut.FindAll("script,img"));
        Assert.Contains("Deleted &lt;document&gt;", cut.Markup);
        Assert.Contains("Chat is saved on this server", cut.Markup);
        Assert.Contains("does not remove excerpts", cut.Markup);
        Assert.DoesNotContain(ui.Http.Calls, x => x.Path.StartsWith("/api/admin", StringComparison.Ordinal));
    }

    [Fact]
    public async Task History_has_empty_error_and_retry_states_and_mobile_toggle_is_keyboard_operable()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync();
        var failed = true;
        ui.Http.Route = r => r.Path == "/api/conversations" && failed ? StubHttpHandler.Error(503, "unavailable", "History unavailable") : null;
        var cut = ui.Render<Chat>();
        Assert.Contains("History unavailable", cut.Markup);
        failed = false;
        await cut.FindAll("button").Single(x => x.TextContent == "Retry history").ClickAsync(new());
        Assert.Contains("No saved conversations yet", cut.Markup);
        var toggle = cut.Find(".history-toggle");
        Assert.Equal("false", toggle.GetAttribute("aria-expanded"));
        toggle.Click();
        Assert.Equal("true", cut.Find(".history-toggle").GetAttribute("aria-expanded"));
        await cut.Find("#history-content").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
        Assert.Equal("false", cut.Find(".history-toggle").GetAttribute("aria-expanded"));
    }

    [Fact]
    public async Task Earlier_pages_preserve_scroll_and_send_failure_keeps_the_typed_question()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync();
        var conversation = Fixtures.Conversation(30);
        ui.Http.Conversations.Add(conversation);
        ui.Http.Messages[conversation.Id] = Enumerable.Range(1, 60).Select(x => Fixtures.Message(x)).ToList();
        var cut = ui.Render<Chat>(p => p.Add(x => x.Id, conversation.Id));
        await cut.FindAll("button").Single(x => x.TextContent == "Load earlier messages").ClickAsync(new());
        Assert.Equal(60, cut.FindAll("[data-message-id]").Count);
        Assert.Single(ui.JSInterop.Invocations, x => x.Identifier == "simple2.captureScroll");
        Assert.Single(ui.JSInterop.Invocations, x => x.Identifier == "simple2.restoreScroll");
        ui.Http.Route = r => r.Method == "POST" && r.Path.EndsWith("/messages", StringComparison.Ordinal) ? StubHttpHandler.Error(502, "provider_error", "Provider unavailable") : null;
        cut.Find("#question").Input("Please keep this draft");
        await cut.Find("form.composer").SubmitAsync(EventArgs.Empty);
        Assert.Equal("Please keep this draft", ui.Chat.Draft);
        Assert.Contains("Provider unavailable", cut.Markup);
        Assert.Equal(60, cut.FindAll("[data-message-id]").Count);
    }

    [Fact]
    public async Task Unavailable_conversation_has_generic_recovery_and_no_composer()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync();
        var cut = ui.Render<Chat>(p => p.Add(x => x.Id, Guid.NewGuid()));
        Assert.Contains("Conversation not found or unavailable", cut.Markup);
        Assert.Empty(cut.FindAll("form.composer"));
        Assert.Contains("Start a new chat", cut.Markup);
    }
}
