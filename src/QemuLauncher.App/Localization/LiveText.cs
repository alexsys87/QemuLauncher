namespace QemuLauncher.App.Localization;

/// <summary>
/// A message made of localized strings that is rendered again in the current language every time it is
/// shown, so messages kept on screen (status lines, errors) follow a language switch instead of staying in
/// the language they were made in. Arguments may be <see cref="LiveText"/> themselves (rendered with
/// ToString), and lambdas passed to <see cref="Of"/> may call <see cref="Loc"/> and <see cref="Formatting"/>.
/// </summary>
public sealed class LiveText
{
    private readonly Func<string> _render;

    private LiveText(Func<string> render) => _render = render;

    /// <summary>The string <paramref name="key"/>.</summary>
    public static LiveText Get(string key) => new(() => Loc.Get(key));

    /// <summary>The string <paramref name="key"/> formatted with <paramref name="args"/>.</summary>
    public static LiveText Format(string key, params object?[] args) => new(() => Loc.Format(key, args));

    /// <summary>Text built by <paramref name="render"/>, called again after a language switch.</summary>
    public static LiveText Of(Func<string> render) => new(render);

    /// <summary>Text that is the same in every language (an exception message, a path); null stays null.</summary>
    public static LiveText? Plain(string? text) => text is null ? null : new(() => text);

    /// <summary>The texts joined with a space, skipping nulls.</summary>
    public static LiveText Join(params LiveText?[] parts) =>
        new(() => string.Join(' ', parts.OfType<LiveText>().Select(p => p.ToString())));

    public override string ToString() => _render();
}
