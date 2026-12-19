using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace RBX_Alt_Manager.Nexus
{
    /// <summary>
    /// Turns NexusDocs.md, as shipped inside this version of the app, into one plain web page, so the Documentation button
    /// always shows the functions this version really has (the old link opened another project's page).
    /// It only knows the little Markdown that file uses: #, ## and ### lines, ``` code blocks, * lists, `code` and **bold**.
    /// </summary>
    public static class NexusDocsPage
    {
        public static string Build(string Markdown)
        {
            StringBuilder Page = new StringBuilder();

            Page.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>Account Control scripting guide</title><style>")
                .Append("body{font:15px/1.55 'Segoe UI',system-ui,sans-serif;max-width:880px;margin:32px auto;padding:0 24px;color:#1b1b1b;background:#fafafa}")
                .Append("h1{font-size:26px;margin:36px 0 8px;border-bottom:1px solid #ddd;padding-bottom:6px}")
                .Append("h2{font:600 15px/1.4 'Cascadia Mono',Consolas,monospace;margin:28px 0 4px;padding:8px 12px;background:#eef1f6;border-radius:6px;overflow-wrap:anywhere}")
                .Append("p{margin:6px 0}p.about{color:#333}ul{margin:6px 0 6px 4px}")
                .Append("pre{background:#f0f0f0;border-radius:6px;padding:12px 14px;overflow:auto;font:13px/1.45 'Cascadia Mono',Consolas,monospace;tab-size:4}")
                .Append("code{background:#ececec;border-radius:4px;padding:1px 5px;font:13px 'Cascadia Mono',Consolas,monospace}pre code{background:none;padding:0}")
                .Append("@media(prefers-color-scheme:dark){body{background:#1f1f1f;color:#e6e6e6}h1{border-color:#444}h2{background:#2b303a}p.about{color:#cfcfcf}pre{background:#2a2a2a}code{background:#333}}")
                .Append("</style></head><body>");

            bool InCode = false, InList = false;
            List<string> Paragraph = new List<string>();

            void EndParagraph()
            {
                if (Paragraph.Count == 0) return;

                Page.Append("<p>").Append(string.Join(" ", Paragraph)).Append("</p>");
                Paragraph.Clear();
            }

            void EndList()
            {
                if (!InList) return;

                Page.Append("</ul>");
                InList = false;
            }

            foreach (string Raw in (Markdown ?? string.Empty).Replace("\r\n", "\n").Split('\n'))
            {
                string Line = Raw.TrimEnd();

                if (Line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    EndParagraph();
                    EndList();

                    Page.Append(InCode ? "</code></pre>" : "<pre><code>");
                    InCode = !InCode;
                    continue;
                }

                if (InCode)
                {
                    Page.Append(WebUtility.HtmlEncode(Raw.Replace("\t", "    "))).Append('\n');
                    continue;
                }

                if (Line.Length == 0)
                {
                    EndParagraph();
                    EndList();
                    continue;
                }

                if (Line.StartsWith("### ", StringComparison.Ordinal)) { EndParagraph(); EndList(); Page.Append("<p class=\"about\">").Append(Inline(Line.Substring(4))).Append("</p>"); }
                else if (Line.StartsWith("## ", StringComparison.Ordinal)) { EndParagraph(); EndList(); Page.Append("<h2>").Append(Inline(Line.Substring(3))).Append("</h2>"); }
                else if (Line.StartsWith("# ", StringComparison.Ordinal)) { EndParagraph(); EndList(); Page.Append("<h1>").Append(Inline(Line.Substring(2))).Append("</h1>"); }
                else if (Line.StartsWith("* ", StringComparison.Ordinal))
                {
                    EndParagraph();

                    if (!InList) { Page.Append("<ul>"); InList = true; }

                    Page.Append("<li>").Append(Inline(Line.Substring(2))).Append("</li>");
                }
                else
                {
                    EndList();
                    Paragraph.Add(Inline(Line));
                }
            }

            EndParagraph();
            EndList();

            if (InCode) Page.Append("</code></pre>");

            return Page.Append("</body></html>").ToString();
        }

        private static readonly Regex Code = new Regex("`([^`]+)`", RegexOptions.Compiled);
        private static readonly Regex Bold = new Regex(@"\*\*([^*]+)\*\*", RegexOptions.Compiled);

        // The file writes \< and \> so GitHub shows them; everything is escaped for HTML first, then `code` and **bold** are marked.
        private static string Inline(string Text)
        {
            string Safe = WebUtility.HtmlEncode(Text.Replace("\\<", "<").Replace("\\>", ">"));

            return Bold.Replace(Code.Replace(Safe, "<code>$1</code>"), "<b>$1</b>");
        }
    }
}
