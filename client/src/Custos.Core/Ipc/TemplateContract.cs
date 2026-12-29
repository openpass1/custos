using Custos.Core.Templates;

namespace Custos.Core.Ipc;

/// <summary>No paths, credentials or other local values are ever read from the signed description.</summary>
public sealed record TemplatePreviewRequest(byte[] Package, string ExpectedPublisher, TemplateBindings Bindings,
    long ConfigRevision);

/// <summary>The confirmation is usable only on the same connection. No confirmation for an incomplete plan.</summary>
public sealed record TemplatePreviewResult(string Text, string? Confirmation);

/// <summary>The service retains the reviewed task. Saving cannot substitute a new set of inputs.</summary>
public sealed record TemplateApplyRequest(string Confirmation);
