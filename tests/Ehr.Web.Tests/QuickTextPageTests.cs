using System.Net;
using Npgsql;
using Xunit;
using static Ehr.Web.Tests.Browser;

namespace Ehr.Web.Tests;

// The quick text page at /quick-texts, on each server, through the same handlers htmx calls. The tests share one database,
// so each one uses its own shortcuts.
public class QuickTextPageTests(WebApps apps) : IClassFixture<WebApps>
{
    [Fact]
    public async Task Home_page_lists_phrases_with_their_text_encoded()
    {
        var shortcut = WebApps.NewShortcut();
        await apps.InsertAsync(shortcut, "<script>alert(1)</script>");

        var html = await (await OpenAsync(apps, apps.OnPrem)).Client.GetStringAsync(QuickTexts, Cancel);

        Assert.Contains(shortcut, html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
        Assert.DoesNotContain("<script>alert(1)", html);
    }

    // What the note editor asks for (note-editor.js), to turn a shortcut typed in a draft into its phrase.
    [Fact]
    public async Task The_list_as_JSON_gives_each_phrase_its_shortcut_and_text()
    {
        var shortcut = WebApps.NewShortcut();
        await apps.InsertAsync(shortcut, "Return to clinic in 4 weeks.");

        using var response = await (await OpenAsync(apps, apps.OnPrem)).Client.GetAsync($"{QuickTexts}?handler=List", Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var listed = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));
        var phrase = Assert.Single(listed.RootElement.EnumerateArray(), p => p.GetProperty("shortcut").GetString() == shortcut);
        Assert.Equal("Return to clinic in 4 weeks.", phrase.GetProperty("body").GetString());
        Assert.Equal(2, phrase.EnumerateObject().Count());
    }

    [Fact]
    public async Task The_list_as_JSON_sends_an_anonymous_request_to_sign_in()
    {
        using var client = CreateClient(apps.OnPrem);

        using var response = await client.GetAsync($"{QuickTexts}?handler=List", Cancel);

        Assert.StartsWith("/sign-in", PathOf(response), StringComparison.Ordinal);
        Assert.NotEqual("application/json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Adding_saves_the_phrase_in_lowercase_and_returns_its_row()
    {
        var shortcut = WebApps.NewShortcut();
        var page = await OpenAsync(apps, apps.OnPrem);

        using var response = await page.PostAsync("Add", ("Shortcut", shortcut.ToUpperInvariant()), ("Body", "No acute distress."));

        var html = await ReadAsync(response);
        Assert.Contains("""<ul hx-swap-oob="beforeend:#quick-texts">""", html);
        Assert.Contains("No acute distress.", html);
        Assert.Equal([(shortcut, "No acute distress.", 1)], await apps.RowsAsync(shortcut));
    }

    [Fact]
    public async Task Adding_a_shortcut_already_in_use_is_refused()
    {
        var shortcut = WebApps.NewShortcut();
        await apps.InsertAsync(shortcut, "First");
        var page = await OpenAsync(apps, apps.OnPrem);

        using var response = await page.PostAsync("Add", ("Shortcut", shortcut), ("Body", "Second"));

        Assert.Contains($"{shortcut} is already in use.", await ReadAsync(response));
        Assert.Equal([(shortcut, "First", 1)], await apps.RowsAsync(shortcut));
    }

    [Theory]
    [InlineData("nad", "Text", "Shortcut must start with a period")]
    [InlineData(".two words", "Text", "Shortcut must start with a period")]
    [InlineData(".abcdefghijklmnopqrstuvwxyz1234567", "Text", "Shortcut must be 32 characters or fewer.")]
    [InlineData(".no-text", " ", "Text is required.")]
    public async Task Invalid_input_is_refused(string shortcut, string body, string message)
    {
        var page = await OpenAsync(apps, apps.OnPrem);

        using var response = await page.PostAsync("Add", ("Shortcut", shortcut), ("Body", body));

        Assert.Contains(message, await ReadAsync(response));
        Assert.Empty(await apps.RowsAsync(shortcut.ToLowerInvariant()));
    }

    [Fact]
    public async Task Edit_starts_from_the_saved_version()
    {
        var id = await apps.InsertAsync(WebApps.NewShortcut(), "Text", version: 3);
        var session = await SignInAsync(apps.OnPrem, await apps.ClinicianAsync());

        var html = await session.Client.GetStringAsync($"{QuickTexts}?handler=Edit&id={id}", Cancel);

        Assert.Contains("name=\"Version\" value=\"3\"", html);
        Assert.Contains("__RequestVerificationToken", html);
    }

    [Fact]
    public async Task Saving_from_the_saved_version_updates_the_phrase()
    {
        var shortcut = WebApps.NewShortcut();
        var id = await apps.InsertAsync(shortcut, "Old text");
        var page = await OpenAsync(apps, apps.OnPrem);

        using var response = await page.PostAsync("Save", ("Id", id), ("Version", 1), ("Shortcut", shortcut), ("Body", "New text"));

        Assert.Contains("New text", await ReadAsync(response));
        Assert.Equal([(shortcut, "New text", 2)], await apps.RowsAsync(shortcut));
    }

    [Fact]
    public async Task Saving_from_an_older_version_saves_nothing_and_shows_both_versions()
    {
        var shortcut = WebApps.NewShortcut();
        var id = await apps.InsertAsync(shortcut, "Saved by someone else", version: 2);
        var page = await OpenAsync(apps, apps.OnPrem);

        using var response = await page.PostAsync("Save", ("Id", id), ("Version", 1), ("Shortcut", shortcut), ("Body", "My edit"));

        var html = await ReadAsync(response);
        Assert.Contains("Saved by someone else", html);
        Assert.Contains("My edit", html);
        // Keep mine posts from their version, so it can save over it.
        Assert.Contains("name=\"Version\" value=\"2\"", html);
        Assert.Equal([(shortcut, "Saved by someone else", 2)], await apps.RowsAsync(shortcut));
    }

    [Fact]
    public async Task Saves_without_the_form_token_are_refused()
    {
        var shortcut = WebApps.NewShortcut();
        var session = await SignInAsync(apps.OnPrem, await apps.ClinicianAsync());
        await session.Client.GetStringAsync(QuickTexts, Cancel);

        using var response = await session.Client.PostAsync($"{QuickTexts}?handler=Add", Form(("Shortcut", shortcut), ("Body", "Text")), Cancel);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(await apps.RowsAsync(shortcut));
    }

    // Both apps hold the certificate the keys are encrypted with: the cloud app rendered a form the on-prem app accepts.
    [Fact]
    public async Task Form_token_keys_are_stored_in_the_database_encrypted_with_the_certificate()
    {
        await OpenAsync(apps, apps.OnPrem);

        await using var connection = await apps.OpenDatabaseAsync();
        await using var command = new NpgsqlCommand("SELECT xml FROM ehr.data_protection_keys", connection);
        await using var reader = await command.ExecuteReaderAsync(Cancel);
        var keys = 0;
        while (await reader.ReadAsync(Cancel))
        {
            keys++;
            var xml = reader.GetString(0);
            Assert.Contains("<encryptedSecret", xml);
            Assert.Contains("decryptorType=\"Microsoft.AspNetCore.DataProtection.XmlEncryption.EncryptedXmlDecryptor", xml);
            Assert.DoesNotContain("<masterKey", xml);
        }

        Assert.True(keys > 0);
    }

    [Fact]
    public async Task Cloud_app_shows_phrases_from_its_database_with_its_forms()
    {
        await apps.InsertAsync(WebApps.NewShortcut(), "Read from the cloud");

        var session = await SignInAsync(apps.Cloud, await apps.ClinicianAsync());
        var html = await session.Client.GetStringAsync(QuickTexts, Cancel);

        Assert.Contains("Read from the cloud", html);
        Assert.Contains("id=\"add-quick-text\"", html);
        Assert.Contains("__RequestVerificationToken", html);
    }
}
