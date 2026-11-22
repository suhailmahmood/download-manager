namespace EDM.Downloads;

/// <summary>Display text for <see cref="AfterDoneAction"/>.</summary>
public static class AfterDoneText
{
    /// <summary>The action as the "when all done" menu names it.</summary>
    public static string Label(this AfterDoneAction a) => a switch
    {
        AfterDoneAction.None => "Do nothing",
        AfterDoneAction.Exit => "Exit EDM",
        AfterDoneAction.Sleep => "Sleep",
        AfterDoneAction.Hibernate => "Hibernate",
        _ => "Shut down",
    };
}
