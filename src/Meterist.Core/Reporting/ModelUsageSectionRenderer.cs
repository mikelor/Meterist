using System.Net;
using System.Text;

namespace Meterist.Core.Reporting;

/// <summary>
/// The opt-in "Model usage" section of the standard report: counts of which models answered a tenant's assistant turns, with no
/// prompts, no people and no prices. Left out unless the report was asked for it, because the standard report is client-facing and
/// evaluation traffic may not belong in it. It does not feed the report manifest, so report diffs are unaffected.
/// </summary>
internal static class ModelUsageSectionRenderer
{
    public static void Render(StringBuilder html, ReportData data)
    {
        if (data.ModelUsage is not { Count: > 0 } summaries)
        {
            return;
        }

        html.Append("""
              <section>
                <div class="eyebrow">Evaluation</div>
                <h2>Model usage</h2>
                <p class="audit-intro">Which models answered the assistant turns captured for each tenant in this period, and whether the engine's Auto picker or the person chose them. <b>Counts only:</b> no prompts and no people are shown, and there is no price, because the only Gemini Enterprise charge seen for current tenants is the seat subscription and this is evaluation data, not spend. It sits outside every spend figure and projection above.</p>

            """);

        foreach (var summary in summaries)
        {
            html.Append($"    <h3 class=\"subsection-tenant\">{WebUtility.HtmlEncode(summary.TenantId)}</h3>\n");
            ModelUsageTables.Append(html, summary);
        }

        html.Append("  </section>\n\n");
    }
}
