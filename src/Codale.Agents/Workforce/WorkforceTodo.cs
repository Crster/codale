namespace Codale.Agents.Workforce;

public enum WorkforceTodoState
{
    /// <summary>Noted, nothing started.</summary>
    Pending,

    /// <summary>Somebody was given work for it.</summary>
    Doing,

    /// <summary>Waiting for the human or for something outside the team; the note says what.</summary>
    Blocked,

    Done,

    /// <summary>Cancelled: it will not be done.</summary>
    Dropped,
}

/// <summary>A task given for a todo that has not reported yet.</summary>
public sealed record WorkforceTodoWork(string AgentId, int TaskId, bool Running);

/// <summary>
/// One line of the manager's checklist: something the human asked for, and where it stands. The manager chooses the id,
/// so it can name the todo in the same reply that creates it.
/// </summary>
public sealed record WorkforceTodo(string Id, string Title, WorkforceTodoState State, string Note, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    /// <summary>Who is on it right now. Never saved: it is true only while the team runs.</summary>
    public IReadOnlyList<WorkforceTodoWork> Work { get; init; } = [];

    public bool IsOpen => State is not (WorkforceTodoState.Done or WorkforceTodoState.Dropped);

    public bool Equals(WorkforceTodo? other) =>
        other is not null && Id == other.Id && Title == other.Title && State == other.State && Note == other.Note &&
        CreatedAt == other.CreatedAt && UpdatedAt == other.UpdatedAt && Work.SequenceEqual(other.Work);

    public override int GetHashCode() => HashCode.Combine(Id, Title, State, Note);
}

/// <summary>What the manager wrote in a <c>&lt;todo&gt;</c> block: a new item, or a change to the one with this id.</summary>
public sealed record WorkforceTodoDraft(string? Id, string Text, string? Status, string? Title);

/// <summary>Where a project's todo list is kept, so it outlives the tab and Codale itself.</summary>
public interface IWorkforceTodos
{
    IReadOnlyList<WorkforceTodo> LoadTodos(string projectPath);

    /// <summary>Replaces the saved list.</summary>
    void SaveTodos(string projectPath, IReadOnlyList<WorkforceTodo> todos);
}
