using Ehr.Data.Accounts;
using Microsoft.Playwright;
using Npgsql;
using Xunit;
using static Ehr.Web.Tests.Browser;
using static Ehr.Web.Tests.SessionBrowser;

namespace Ehr.Web.Tests;

// Quick text in the note editor, in a real browser: a shortcut typed as a word of its own, then a space or a new line,
// becomes its phrase (note-editor.js), and the draft is saved with the phrase. The tests share one database, so each
// uses its own shortcut. In the browser collection, for the reason AiReviewBrowserTests gives.
[Collection(BrowserTests.Collection)]
public class QuickTextExpansionBrowserTests(WebApps apps) : IClassFixture<WebApps>
{
    const string Phrase = "No acute distress.";

    // A new draft's editor, open in Chromium as a clinician with the patient on their panel, once the editor has the
    // phrases: it fetches them as it opens, and until then nothing expands.
    async Task InEditorAsync(string name, string shortcut, Func<IPage, Guid, Task> test)
    {
        var clinician = await apps.CreateStaffAsync(name, StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", name.Replace(" ", "", StringComparison.Ordinal));
        await apps.AssignAsync(clinician, patient);
        var session = await SignInAsync(apps.OnPrem, clinician);
        using var created = await PostFormAsync(session.Client, $"/patients/{patient}?handler=NewNote", $"/patients/{patient}");
        await using var server = await ClinicalBrowserHost.StartAsync(apps);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await AiReviewBrowserTests.LaunchAsync(playwright);
        await using var context = await ContextAsync(browser, session);
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.PageError += (_, error) => errors.Add(error);
        await page.GotoAsync(server.Url + PathOf(created));

        for (var tries = 0; ; tries++)
        {
            await page.FillAsync("textarea[name=Assessment]", "");
            await page.FocusAsync("textarea[name=Assessment]");
            await page.Keyboard.TypeAsync(shortcut + " ");
            if (await page.InputValueAsync("textarea[name=Assessment]") == Phrase + " ")
            {
                break;
            }

            Assert.True(tries < 50, $"{shortcut} typed in the editor never became its phrase.");
            await Task.Delay(100, Cancel);
        }

        await page.FillAsync("textarea[name=Assessment]", "");
        await test(page, patient);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task A_shortcut_typed_as_a_word_becomes_its_phrase_and_the_draft_is_saved_with_it()
    {
        var shortcut = WebApps.NewShortcut();
        await apps.InsertAsync(shortcut, Phrase);
        await InEditorAsync("Dr. Quick Text", shortcut, async (page, patient) =>
        {
            // After a space, in the middle of a sentence, and in capitals: shortcuts are kept in lowercase.
            await page.FocusAsync("textarea[name=Objective]");
            await page.Keyboard.TypeAsync($"Alert. {shortcut.ToUpperInvariant()} Lungs clear.");
            Assert.Equal($"Alert. {Phrase} Lungs clear.", await page.InputValueAsync("textarea[name=Objective]"));

            // After a new line, with the caret left after it.
            await page.FocusAsync("textarea[name=Plan]");
            await page.Keyboard.TypeAsync(shortcut);
            await page.Keyboard.PressAsync("Enter");
            await page.Keyboard.TypeAsync("Fluids.");
            Assert.Equal($"{Phrase}\nFluids.", await page.InputValueAsync("textarea[name=Plan]"));

            await page.Clock.RunForAsync(1000);
            await page.WaitForFunctionAsync("document.getElementById('note-save-status').textContent === 'Saved'");
            await using var db = await apps.OpenDatabaseAsync();
            await using var command = new NpgsqlCommand("SELECT objective || '|' || plan FROM ehr.clinical_drafts WHERE patient_id = @patient", db);
            command.Parameters.AddWithValue("patient", patient);
            // A browser posts a textarea's new line as a carriage return and a line feed, as any draft is saved.
            Assert.Equal($"Alert. {Phrase} Lungs clear.|{Phrase}\r\nFluids.", (string?)await command.ExecuteScalarAsync(Cancel));
        });
    }

    [Fact]
    public async Task Only_a_shortcut_typed_as_a_word_of_its_own_is_expanded_and_one_undo_brings_it_back()
    {
        var shortcut = WebApps.NewShortcut();
        await apps.InsertAsync(shortcut, Phrase);
        await InEditorAsync("Dr. Quick Text Only", shortcut, async (page, _) =>
        {
            // Not inside a word, not as the start of a longer one, and not a shortcut nobody added.
            await page.FocusAsync("textarea[name=Subjective]");
            var typed = $"see{shortcut} x {shortcut}s y {WebApps.NewShortcut()} z ";
            await page.Keyboard.TypeAsync(typed);
            Assert.Equal(typed, await page.InputValueAsync("textarea[name=Subjective]"));

            // Not when it is pasted.
            await page.Context.GrantPermissionsAsync(["clipboard-read", "clipboard-write"]);
            await page.EvaluateAsync("text => navigator.clipboard.writeText(text)", shortcut + " ");
            await page.FillAsync("textarea[name=Subjective]", "");
            await page.FocusAsync("textarea[name=Subjective]");
            await page.Keyboard.PressAsync("ControlOrMeta+v");
            await page.WaitForFunctionAsync("document.querySelector('textarea[name=Subjective]').value !== ''");
            Assert.Equal(shortcut + " ", await page.InputValueAsync("textarea[name=Subjective]"));

            // One undo turns the phrase back into what was typed, and the undo itself isn't expanded again.
            await page.FillAsync("textarea[name=Objective]", "");
            await page.FocusAsync("textarea[name=Objective]");
            await page.Keyboard.TypeAsync(shortcut + " ");
            Assert.Equal(Phrase + " ", await page.InputValueAsync("textarea[name=Objective]"));
            await page.Keyboard.PressAsync("ControlOrMeta+z");
            Assert.Equal(shortcut + " ", await page.InputValueAsync("textarea[name=Objective]"));
        });
    }

    [Fact]
    public async Task A_phrase_of_several_lines_put_in_before_other_text_leaves_the_caret_just_after_it()
    {
        var shortcut = WebApps.NewShortcut();
        await apps.InsertAsync(shortcut, Phrase);
        // Kept with a carriage return and a line feed, as a phrase typed in a browser is posted; a textarea holds one
        // character for each, so counting two put the caret a character further along for each line break.
        var lines = WebApps.NewShortcut();
        await apps.InsertAsync(lines, "Line one.\r\nLine two.\r\nLine three.");
        await InEditorAsync("Dr. Quick Text Lines", shortcut, async (page, _) =>
        {
            await page.FillAsync("textarea[name=Plan]", "AAA ZZZ");
            await page.EvaluateAsync("() => { const plan = document.querySelector('textarea[name=Plan]'); plan.focus(); plan.setSelectionRange(4, 4); }");
            await page.Keyboard.TypeAsync(lines + " ");
            await page.Keyboard.TypeAsync("X");
            Assert.Equal("AAA Line one.\nLine two.\nLine three. XZZZ", await page.InputValueAsync("textarea[name=Plan]"));
        });
    }
}
