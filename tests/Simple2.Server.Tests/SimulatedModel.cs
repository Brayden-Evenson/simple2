using Simple2.Server.Rag;

namespace Simple2.Server.Tests;

// ONLY structural/security/failure tests. This is NOT a substitute for the opt-in real OpenRouter suite.
internal sealed class SimulatedModel : IModelClient
{
    private int embeds;
    private int completions;
    public int EmbedCalls => embeds;
    public int CompletionCalls => completions;
    public int Dimensions { get; set; } = 3;
    public Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<double[]>>>? OnEmbed { get; set; }
    public Func<IReadOnlyList<ModelMessage>, CancellationToken, Task<string>>? OnComplete { get; set; }
    public IReadOnlyList<ModelMessage>? LastContext { get; private set; }

    public async Task<IReadOnlyList<double[]>> EmbedAsync(IReadOnlyList<string> inputs, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref embeds);
        if (OnEmbed is not null) return await OnEmbed(inputs, cancellationToken);
        return inputs.Select(_ => Enumerable.Range(1, Dimensions).Select(x => (double)x).ToArray()).ToArray();
    }
    public async Task<string> CompleteAsync(IReadOnlyList<ModelMessage> messages, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref completions);
        LastContext = messages;
        return OnComplete is null ? "Simulated structural-test answer [1]." : await OnComplete(messages, cancellationToken);
    }
}
