using Alcifra.Client.Models;

namespace Alcifra.Client.Services;

/// <summary>
/// The outcome of a mutation that changes a listing row (ADR 1280): whether it succeeded and, where the server
/// answered with one, the row itself — already in the pane's node shape. <see cref="Row"/> is null when the
/// server's answer carried no row (or the mutation has no listing row), and the shell falls back to reloading.
/// </summary>
public sealed record RowMutation(bool Ok, BrowseNode? Row = null);
