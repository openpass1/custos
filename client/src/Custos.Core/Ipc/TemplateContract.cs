using Custos.Core.Templates;

namespace Custos.Core.Ipc;

/// <summary>No paths, credentials or other local values are ever read from the signed description.</summary>
public sealed record TemplatePreviewRequest(byte[] Package, string ExpectedPublisher, TemplateBindings Bindings,
    long ConfigRevision, TemplateChangeChoice? Change = null);

/// <summary>Local only. Does not probe any resources or create a review token.</summary>
public sealed record TemplateStatusRequest(byte[] Package, string ExpectedPublisher, long ConfigRevision);

/// <summary>Only the reviewing administrator can see the saved slot IDs. No task or account secrets.</summary>
public sealed record TemplateStatusResult(string State, string? TaskId = null, string? TaskName = null,
    int TaskRevision = 0, int Revision = 0, int MaxRevision = 0, bool LocalChanges = false,
    byte[]? CurrentPackage = null, byte[]? PreviousPackage = null, Dictionary<string, string>? SlotIds = null,
    string[]? Conflicts = null, string[]? Changes = null, TemplateRuleDiff[]? Rules = null);

/// <summary>Explicit lists preserve different mask boundaries. Booleans are represented by one literal.</summary>
public sealed record TemplateRuleDiff(string Field, string[] Before, string[] Local, string[] Incoming);

/// <summary>Choices apply only to the same task and revision, never to reordered slots by index.</summary>
public sealed record TemplateChangeChoice(string TaskId, int TaskRevision, bool Rollback, bool AcceptChanges,
    string ConflictChoice = "", bool QuiesceConfirmed = false, bool GlobalRolesConfirmed = false);

/// <summary>The confirmation is usable only on the same connection. No confirmation for an incomplete plan.</summary>
public sealed record TemplatePreviewResult(string Text, string? Confirmation);

/// <summary>The service retains the reviewed task. Saving cannot substitute a new set of inputs.</summary>
public sealed record TemplateApplyRequest(string Confirmation);
