using Xunit;

namespace Charter.Server.Tests;

/// <summary>
/// What makes "Send to agent" available once a listening agent has emptied the queues (Charter #279): the
/// server remembers that feedback was saved since the last hand-off, independently of the queues.
/// </summary>
public sealed class UnsentFeedbackTests
{
    [Fact]
    public void Feedback_stays_unsent_until_the_reviewer_hands_the_round_off()
    {
        var store = new ReviewSubmissionStore();
        Assert.False(store.HasUnsentFeedback);

        store.NoteFeedback("note-1");
        Assert.True(store.HasUnsentFeedback);

        var submission = store.Submit(annotations: 0, answers: 0);
        Assert.False(store.HasUnsentFeedback);

        Assert.True(store.Ack(submission.Sequence));
        Assert.False(store.HasUnsentFeedback);
    }

    [Fact]
    public void Feedback_saved_after_a_hand_off_belongs_to_the_next_round()
    {
        var store = new ReviewSubmissionStore();
        store.NoteFeedback("note-1");
        var first = store.Submit(1, 0);

        store.NoteFeedback("note-1");
        Assert.True(store.Ack(first.Sequence));

        Assert.True(store.HasUnsentFeedback);
    }

    [Fact]
    public void A_note_taken_back_before_an_agent_received_it_leaves_nothing_to_send()
    {
        var store = new ReviewSubmissionStore();
        store.NoteFeedback("note-1");
        store.NoteFeedback("note-2");

        store.WithdrawFeedback("note-1");
        Assert.True(store.HasUnsentFeedback);

        store.WithdrawFeedback("note-2");
        Assert.False(store.HasUnsentFeedback);
    }

    [Fact]
    public void Saving_feedback_is_not_itself_a_hand_off()
    {
        var store = new ReviewSubmissionStore();

        store.NoteFeedback("note-1");

        Assert.Null(store.Peek());
    }
}
