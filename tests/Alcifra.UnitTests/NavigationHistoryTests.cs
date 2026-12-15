using Alcifra.Presentation;

namespace Alcifra.UnitTests;

public sealed class NavigationHistoryTests
{
    private readonly record struct Place(int Folder, int? Item);

    [Fact]
    public void Recording_moves_the_current_place_onto_the_back_stack()
    {
        var history = new NavigationHistory<Place>();

        Assert.False(history.HasCurrent);
        Assert.False(history.CanGoBack);
        Assert.False(history.CanGoForward);

        Assert.True(history.Record(new Place(1, null)));
        Assert.True(history.Record(new Place(1, 10)));
        Assert.True(history.Record(new Place(2, null)));

        Assert.Equal(new Place(2, null), history.Current);
        Assert.True(history.CanGoBack);
        Assert.False(history.CanGoForward);
        Assert.Equal([new Place(1, null), new Place(1, 10)], history.BackEntries);
    }

    [Fact]
    public void A_repeated_visit_to_the_current_place_is_ignored()
    {
        var history = new NavigationHistory<Place>();
        history.Record(new Place(1, null));
        history.Record(new Place(1, 10));

        Assert.False(history.Record(new Place(1, 10)));
        Assert.Single(history.BackEntries);
        Assert.Equal(new Place(1, 10), history.Current);
    }

    [Fact]
    public void Back_and_forward_walk_the_history_and_a_new_visit_clears_forward()
    {
        var history = new NavigationHistory<Place>();
        history.Record(new Place(1, null));
        history.Record(new Place(2, null));
        history.Record(new Place(3, 30));

        Assert.True(history.TryBack(out var back1));
        Assert.Equal(new Place(2, null), back1);
        Assert.True(history.CanGoForward);
        Assert.Equal(new Place(2, null), history.Current);

        Assert.True(history.TryForward(out var forward1));
        Assert.Equal(new Place(3, 30), forward1);
        Assert.False(history.CanGoForward);

        Assert.True(history.TryBack(out _));
        Assert.True(history.TryBack(out var root));
        Assert.Equal(new Place(1, null), root);
        Assert.False(history.TryBack(out _));

        history.Record(new Place(4, null));
        Assert.False(history.CanGoForward);
        Assert.Equal([new Place(1, null)], history.BackEntries);
        Assert.Equal(new Place(4, null), history.Current);
    }

    [Fact]
    public void The_capacity_drops_the_oldest_back_entry()
    {
        var history = new NavigationHistory<Place>(capacity: 2);
        history.Record(new Place(1, null));
        history.Record(new Place(2, null));
        history.Record(new Place(3, null));
        history.Record(new Place(4, null));

        Assert.Equal([new Place(2, null), new Place(3, null)], history.BackEntries);
        Assert.Equal(new Place(4, null), history.Current);
    }

    [Fact]
    public void Clear_resets_every_stack()
    {
        var history = new NavigationHistory<Place>();
        history.Record(new Place(1, null));
        history.Record(new Place(2, null));
        history.TryBack(out _);

        history.Clear();

        Assert.False(history.HasCurrent);
        Assert.False(history.CanGoBack);
        Assert.False(history.CanGoForward);
        Assert.Empty(history.BackEntries);
        Assert.Empty(history.ForwardEntries);
    }
}
