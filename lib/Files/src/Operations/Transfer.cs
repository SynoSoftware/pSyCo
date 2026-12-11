using System.Collections.Immutable;
using System.Threading.Channels;

namespace Syno.Files;

public enum TransferDecision { Skip, KeepBoth, Replace }

public readonly record struct TransferQuestionId(long Value);

public sealed record TransferQuestion(TransferQuestionId QuestionId, string Source, string Destination, TransferConflict Reason,
    bool CanReplace)
{
    public FileAttributes ProtectedAttributes { get; init; }
}

/// <summary>Observes a transfer and accepts answers to its file placement questions.</summary>
public class TransferRun : Operation<TransferProgress, TransferReport>
{
    private readonly TransferAnswers _answers;

    internal TransferRun(TransferAnswers answers,
        Func<Operation<TransferProgress, TransferReport>, CancellationToken, Task<TransferReport>> run,
        CancellationToken token, CancellationToken laneToken) : base(run, token, laneToken) => _answers = answers;

    /// <remarks>An accepted answer is applied by the worker. Its outcome appears in the report.</remarks>
    public bool Answer(TransferQuestionId question, TransferDecision decision) => _answers.Answer(this, question, decision);
}

internal readonly record struct TransferAnswer(TransferQuestionId QuestionId, TransferDecision Decision);

/// <summary>Progress that publishes file placement questions: Copy's and copy out's.</summary>
internal interface IQuestionProgress<TSelf> where TSelf : struct
{
    ImmutableDictionary<TransferQuestionId, TransferQuestion> Questions { get; }
    TSelf WithQuestions(ImmutableDictionary<TransferQuestionId, TransferQuestion>? pending);
}

internal sealed class TransferAnswers
{
    private readonly Lock _gate = new();
    private readonly Channel<TransferAnswer> _answers =
        Channel.CreateUnbounded<TransferAnswer>(new UnboundedChannelOptions { SingleReader = true });
    private long _next;

    internal ChannelReader<TransferAnswer> Ready => _answers.Reader;

    internal TransferQuestionId Ask<TProgress, TReport>(Operation<TProgress, TReport> operation, TransferItem.Conflict conflict,
        bool canReplace, FileAttributes protectedAttributes) where TProgress : struct, IQuestionProgress<TProgress>
    {
        lock (_gate)
        {
            var id = new TransferQuestionId(++_next);
            var questions = operation.ReadProgress().Progress.Questions;
            var question = new TransferQuestion(id, conflict.Source, conflict.Destination, conflict.Reason, canReplace)
            {
                ProtectedAttributes = protectedAttributes
            };
            Publish(operation, questions.Add(id, question));
            return id;
        }
    }

    internal bool Answer<TProgress, TReport>(Operation<TProgress, TReport> operation, TransferQuestionId id, TransferDecision decision)
        where TProgress : struct, IQuestionProgress<TProgress>
    {
        lock (_gate)
        {
            var questions = operation.ReadProgress().Progress.Questions;
            if (operation.IsStopping || !questions.TryGetValue(id, out var question))
                return false;
            if (decision is not (TransferDecision.Skip or TransferDecision.KeepBoth) &&
                !(decision == TransferDecision.Replace && question.CanReplace))
                return false;

            Publish(operation, questions.Remove(id));
            return _answers.Writer.TryWrite(new TransferAnswer(id, decision));
        }
    }

    internal void Close<TProgress, TReport>(Operation<TProgress, TReport> operation) where TProgress : struct, IQuestionProgress<TProgress>
    {
        lock (_gate)
        {
            _answers.Writer.Complete();
            var questions = operation.ReadProgress().Progress.Questions;
            if (!questions.IsEmpty)
                Publish(operation, questions.Clear());
        }
    }

    private static void Publish<TProgress, TReport>(Operation<TProgress, TReport> operation,
        ImmutableDictionary<TransferQuestionId, TransferQuestion> questions) where TProgress : struct, IQuestionProgress<TProgress> =>
        operation.Update(questions, static (progress, pending) => progress.WithQuestions(pending.IsEmpty ? null : pending));
}
