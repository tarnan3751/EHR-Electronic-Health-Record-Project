using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Ehr.Web.Areas.Clinical.Pages.Patients.Notes;

// Runs AFTER the page transaction filter has rolled back its failed transaction. Never turn a database exception
// into a successful handler result inside that transaction: PostgreSQL has already aborted it.
public sealed class NoteWriteExceptionFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.ActionDescriptor is not PageActionDescriptor page
            || !page.ViewEnginePath.StartsWith("/Patients/Notes/", StringComparison.Ordinal))
        {
            return;
        }

        if (!IsWriteConflict(context.Exception))
        {
            return;
        }

        context.Result = context.HttpContext.Request.Headers.ContainsKey("HX-Request")
            ? new JsonResult(new { errors = new[] { Message } }) { StatusCode = 409 }
            : new ContentResult { Content = Message, StatusCode = 409 };
        context.ExceptionHandled = true;
    }

    // What a note write says, with a 409, when the database refused it because the draft changed or was signed at the
    // same moment: the pages here, and the desktop's notes API (Api/Desktop/DesktopNotesApi.cs), which isn't a page.
    public const string Message = "The saved draft changed or was signed. Open the chart in another tab and compare before trying again.";

    // A refusal of that kind: another writer committed first (a concurrency check), or the database's check or unique
    // index refused the write (ehr.finalize_clinical_note, one note a draft).
    public static bool IsWriteConflict(Exception exception) =>
        exception is DbUpdateConcurrencyException
        || exception is DbUpdateException
        {
            InnerException: PostgresException
            { SqlState: PostgresErrorCodes.CheckViolation or PostgresErrorCodes.UniqueViolation }
        };
}
