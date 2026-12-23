using System.Windows;
using System.Windows.Controls;

namespace AgentDeck;

public partial class MainWindow
{
    private BlogPlan? PrepareBlogPlan(string request, Attachment[] files, Project chat, AgentProfile? agent, IEnumerable<Capability> catalog)
    {
        var permitted = Connectors.Active.Select(a => a.Id)
            .Where(id => agent?.Connections is not { } ids || ids.Contains(id)).ToArray();
        var apps = permitted.Contains(Connectors.AppsServer) ? permitted.Concat(Connectors.Connected) : permitted;
        var names = catalog.Where(s => s.Kind == "Skill" && s.Portable).Select(s => s.Name);
        return BlogWorkflow.Plan(request, files, GitLinks, names, apps, GitAccounts.Count > 0,
            ComfyFolder is not null, chat.Repository);
    }

    private string BlogGuidance(BlogPlan plan, Project chat)
    {
        var hint = "\n\nEditorial workflow for this request only. " + plan.Guidance;
        if (plan.Missing.Length > 0)
            hint += " These integrations were not detected for this request: " + string.Join(", ", plan.Missing) +
                ". Complete the draft with available sources, and identify only required blockers.";
        if (plan.Suggestions.Any(s => s.StartsWith("Choose a local", StringComparison.Ordinal) || s.StartsWith("Choose an existing", StringComparison.Ordinal)))
            hint += store.Load("blog-art:" + chat.Id, "") switch
            {
                "none" => " In this chat the user prefers text only unless they request images.",
                "local" => " In this chat the user prefers local ComfyUI when requesting images. Do not start a render without a request.",
                _ => ""
            };
        return hint;
    }

    private void ShowBlogActions(BlogPlan plan, Project chat)
    {
        var panel = new StackPanel { Margin = new Thickness(14, 0, 14, 12) };
        panel.Children.Add(Muted(string.Join("\n", plan.Suggestions)));
        var actions = new WrapPanel();
        void Offer(string label, Action action)
        {
            var button = Quiet(label);
            button.Click += (_, _) => { if (project?.Id == chat.Id) action(); };
            actions.Children.Add(button);
        }
        void Draft(string request)
        {
            if (Prompt.Text.Length != 0 || draft.Count != 0 || activeRun is not null)
            {
                ComposerStatus.Text = "Finish the current draft or run first.";
                return;
            }
            Prompt.Text = request;
            Prompt.CaretIndex = request.Length;
            Prompt.Focus();
        }
        foreach (var name in plan.Missing)
        {
            if (name == "GitHub") Offer("Connect GitHub", () => ShowGitHub(this, new RoutedEventArgs()));
            else if (name == "Second Brain") Offer("Second Brain settings", () => ShowConnectors(this, new RoutedEventArgs()));
            else if (name == "ComfyUI") Offer("Set up ComfyUI", EditCompute);
            else Offer("Connect " + name, () => _ = OpenAppsAsync(name));
        }
        if (plan.Suggestions.Contains("Choose the website repository or CMS") && !plan.Missing.Contains("GitHub"))
            Offer("Choose repository", () => ShowGitHub(this, new RoutedEventArgs()));
        Offer("Check sources", () => Draft("Verify the claims in the blog draft above against primary sources. Link each source and flag unsupported statements. Keep it a draft."));
        if (plan.Repository is not null)
            Offer("Review before PR", () => Draft($"Review the blog draft for {plan.Repository}. Check existing posts, front matter, links and image paths. Show the diff and local preview if available. Do not push, open a PR or publish."));
        Offer("Image preference", () =>
        {
            var menu = new ContextMenu();
            foreach (var (name, value) in new[] { ("Ask each time", ""), ("Prefer local ComfyUI when requested", "local"), ("Text only by default", "none") })
            {
                var item = new MenuItem { Header = name, IsChecked = store.Load("blog-art:" + chat.Id, "") == value };
                item.Click += (_, _) =>
                {
                    store.Save("blog-art:" + chat.Id, value);
                    ComposerStatus.Text = "Blog images in this chat · " + name;
                };
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
        });
        panel.Children.Add(actions);
        Conversation.Children.Add(panel);
    }
}
