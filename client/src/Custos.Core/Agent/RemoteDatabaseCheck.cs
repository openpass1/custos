using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Remote;

namespace Custos.Core.Agent;

/// <summary>Keep verified names available to the wizard even when «All databases» would fail.</summary>
public static class RemoteDatabaseCheck
{
    public static void Read(HelperClient helper, HelperInfo info, RemoteDatabaseChoice? choice, RemoteTestResult result, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(helper);
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(result);
        var warnings = new List<string>();
        foreach (string engine in info.DbEngines)
        {
            var databases = new RemoteDatabases { Engine = engine };
            result.Databases.Add(databases);
            try
            {
                var (names, skipped) = helper.DbList(engine, cancellationToken);
                databases.Names = names;
                if (skipped)
                {
                    if (choice is { AllDatabases: false })
                    {
                        warnings.Add(Messages.Format(Messages.RemoteDbNamesSkipped, DbEngines.Title(engine)));
                    }
                    else
                    {
                        databases.Error = Messages.RemoteDbListPartial;
                    }
                }
            }
            catch (HelperException ex)
            {
                databases.Error = ex.Message;
            }

            if (databases.Error is not null)
            {
                result.Error ??= DbEngines.Title(engine) + ": " + databases.Error;
            }
        }

        if (choice is { AllDatabases: false })
        {
            var found = result.Databases.SelectMany(d => d.Names.Select(n => RemoteDatabaseChoice.Key(d.Engine, n)))
                .ToHashSet(StringComparer.Ordinal);
            if (choice.Include.Any(key => !found.Contains(key)))
            {
                result.Error ??= Messages.RemoteDbSelectionMissing;
            }
        }

        result.Warnings = warnings.Count > 0 ? string.Join(Environment.NewLine, warnings) : null;
    }
}
