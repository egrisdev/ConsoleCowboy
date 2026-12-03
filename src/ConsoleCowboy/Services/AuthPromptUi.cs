using System.Windows;
using System.Windows.Threading;
using ConsoleCowboy.Core.Models;
using ConsoleCowboy.Core.Ssh;
using ConsoleCowboy.Views;

namespace ConsoleCowboy.Services;

/// <summary>Shows server login prompts (verification codes, extra factors) to the user. Safe to call from any thread.</summary>
internal static class AuthPromptUi
{
    public static AuthPromptHandler CreateHandler(Connection connection) => request =>
        UiPrompts.Run(() =>
        {
            var dlg = new AuthPromptDialog(connection, request) { Owner = UiPrompts.Owner };
            return dlg.ShowDialog() == true ? dlg.Answers : null;
        }, (IReadOnlyList<string>?)null);
}

/// <summary>Runs modal prompts raised from background threads one at a time on the UI thread.</summary>
internal static class UiPrompts
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static Window? Owner =>
        Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current?.MainWindow;

    /// <exception cref="OperationCanceledException">Cancelled before the prompt showed.</exception>
    public static T Run<T>(Func<T> prompt, T fallback, CancellationToken cancel = default)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return fallback;
        if (dispatcher.CheckAccess()) return prompt();

        // Several background connections (e.g. "Run command" on a whole tag) may ask at once: queue them.
        Gate.Wait(cancel);
        try
        {
            return dispatcher.Invoke(prompt, DispatcherPriority.Send, cancel);
        }
        finally
        {
            Gate.Release();
        }
    }
}
