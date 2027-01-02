namespace Rowles.LeanCorpus.Analysis.Analysers;

public static partial class AnalyserFactory
{
    /// <summary>The longest name <see cref="Register(string, string, Func{IAnalyser})"/> accepts.</summary>
    public const int MaxNameLength = 128;

    // The start of every identity in analysis-versions.json.
    private const string BuiltInIdentityPrefix = "rowles-analysis/";

    private static readonly Lock RegistrationLock = new();
    private static readonly Dictionary<string, RegisteredAnalyser> Registrations = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the names of the analysers added with <see cref="Register(string, string, Func{IAnalyser})"/>, in order.</summary>
    /// <remarks>A copy, so later registrations do not change it. Names are compared without regard to case.</remarks>
    public static IReadOnlyList<string> RegisteredAnalysers
    {
        get
        {
            lock (RegistrationLock)
                return [.. Registrations.Keys.Order(StringComparer.OrdinalIgnoreCase)];
        }
    }

    /// <summary>
    /// Registers an analyser of your own, so <see cref="Create(string)"/> and <see cref="GetDefaultAnalysisId"/> accept
    /// its name.
    /// </summary>
    /// <param name="name">
    /// The name: 1 to <see cref="MaxNameLength"/> printable, non-space characters. Case does not matter. It cannot be
    /// <c>standard</c>, <c>keyword</c> or anything that stands for a built-in language. The part before the first hyphen
    /// decides that, so <c>en-products</c> is English and <c>my-products</c> is Burmese: use <c>products-en</c>.
    /// </param>
    /// <param name="analysisId">
    /// The identity of the analyser's output, such as <c>myapp/products/1</c>, with the rules of
    /// <see cref="AnalysisIdentity.Assign"/>. Change it whenever the output can change. An index records it for each field
    /// and refuses another one. Identities that start with <c>rowles-analysis/</c> belong to the built-in analysers.
    /// </param>
    /// <param name="create">
    /// Creates the analyser. It is called for every <see cref="Create(string)"/>, possibly from several threads at once,
    /// and not by this method.
    /// </param>
    /// <exception cref="ArgumentNullException">Thrown when an argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown when the name or the identity is not valid, or belongs to a built-in analyser.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the name is registered with another identity, or the identity with another name.
    /// </exception>
    /// <remarks>
    /// <para>Register before you open an index that uses the name. A registration lasts for the life of the process.
    /// Registering the same name and identity again does nothing, and the first <paramref name="create"/> stays.</para>
    /// <para>The analysers that <see cref="Create(string)"/> returns declare <paramref name="analysisId"/>. It throws
    /// <see cref="InvalidOperationException"/> when <paramref name="create"/> returns <see langword="null"/>, or an analyser
    /// that already declares another identity. An analyser that several threads use must implement
    /// <see cref="IThreadLocalAnalyser"/>, as <see cref="Analyser"/> does.</para>
    /// </remarks>
    /// <example>
    /// <code>
    /// AnalyserFactory.Register("products", "myapp/products/1", () =&gt; new Analyser(
    ///     new Tokeniser(), new LowercaseFilter(), new TextFoldingFilter(TextFolding.General)));
    ///
    /// var config = new IndexWriterConfig { DefaultAnalyser = AnalyserFactory.Create("products") };
    /// </code>
    /// </example>
    public static void Register(string name, string analysisId, Func<IAnalyser> create)
    {
        ValidateName(name);
        AnalysisIdentity.Validate(analysisId, nameof(analysisId));
        if (analysisId.StartsWith(BuiltInIdentityPrefix, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Identities that start with '{BuiltInIdentityPrefix}' belong to the built-in analysers.", nameof(analysisId));
        ArgumentNullException.ThrowIfNull(create);

        lock (RegistrationLock)
        {
            if (Registrations.TryGetValue(name, out var existing))
            {
                if (string.Equals(existing.AnalysisId, analysisId, StringComparison.Ordinal))
                    return;
                throw new InvalidOperationException(
                    $"Analyser '{existing.Name}' is already registered with the identity '{existing.AnalysisId}'; it cannot be replaced by '{analysisId}'.");
            }

            foreach (var other in Registrations.Values)
            {
                if (string.Equals(other.AnalysisId, analysisId, StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"The identity '{analysisId}' already belongs to analyser '{other.Name}'. Give '{name}' its own, so an index can tell them apart.");
            }

            Registrations.Add(name, new RegisteredAnalyser(name, analysisId, create));
        }
    }

    private static void ValidateName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length is 0 or > MaxNameLength)
            throw new ArgumentException($"An analyser name must have 1 to {MaxNameLength} characters.", nameof(name));
        foreach (char character in name)
        {
            if (char.IsWhiteSpace(character) || char.IsControl(character))
                throw new ArgumentException("An analyser name must not contain whitespace or control characters.", nameof(name));
        }

        // The Server's schemas use these two names for StandardAnalyser and KeywordAnalyser.
        if (name.Equals("standard", StringComparison.OrdinalIgnoreCase) || name.Equals("keyword", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"'{name}' is the name of a built-in analyser.", nameof(name));
        if (FindLanguage(name) is { } language)
            throw new ArgumentException(
                $"'{name}' already stands for the built-in language '{language.Tag}', because the part before the first hyphen names a language. Choose another name.", nameof(name));
    }

    private static RegisteredAnalyser? FindRegistered(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        lock (RegistrationLock)
            return Registrations.GetValueOrDefault(name);
    }

    /// <summary>An analyser added by the application.</summary>
    private sealed record RegisteredAnalyser(string Name, string AnalysisId, Func<IAnalyser> Create)
    {
        /// <summary>Calls the application's code, so never call this while holding the lock.</summary>
        public IAnalyser CreateIdentified()
        {
            var analyser = Create() ?? throw new InvalidOperationException($"The function registered for analyser '{Name}' returned null.");
            string? declared = AnalysisIdentity.Of(analyser);
            if (declared is null)
                return AnalysisIdentity.Assign(analyser, AnalysisId);
            if (string.Equals(declared, AnalysisId, StringComparison.Ordinal))
                return analyser;
            throw new InvalidOperationException(
                $"Analyser '{Name}' is registered with the identity '{AnalysisId}', but the analyser declares '{declared}'.");
        }
    }
}
