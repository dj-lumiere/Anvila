using Builder.Diagnostics;
using SyntaxTree;
using TypeModel.Symbols;

namespace Builder.Verification;

public sealed partial class SemanticVerifier
{
    /// <summary>
    /// RV-S449: a free routine of the program with the name and parameter types of a routine the standard library shows
    /// to every file without an import (<c>System</c>, the modules under it and the language's prelude). A
    /// call by that name could mean either one, and the builder would pick one without a word (an imported
    /// <c>stop()</c> lost to the library's <c>stop()</c>, which stops the program). The program's routine is the one
    /// to rename.
    /// </summary>
    private void ReportRoutinesSameAsStandard(List<(Program Program, string FilePath)> files)
    {
        foreach ((Program program, string filePath) in files)
        {
            if (_registry.IsStandardLibraryFile(filePath: filePath))
            {
                continue;
            }

            foreach (ISyntaxTreeNode declaration in program.Declarations)
            {
                if (declaration is not RoutineDeclaration { ResolvedInfo: { } routine } written ||
                    routine.OwnerType != null || routine.IsSynthesized || routine.GenericParameters is { Count: > 0 } ||
                    FindStandardRoutineLike(routine: routine) is not { } standard)
                {
                    continue;
                }

                ReportSameAsStandard(routine: routine, standard: standard, location: written.Location);
            }
        }
    }

    /// <summary>Reports RV-S449 for <paramref name="routine"/>, which a call could not tell from the library's
    /// <paramref name="standard"/>.</summary>
    internal void ReportSameAsStandard(RoutineInfo routine, RoutineInfo standard, SourceLocation location)
    {
        ReportError(code: SemanticDiagnosticCode.RoutineSameAsStandard,
            message: $"Your routine '{Signature(routine: routine)}' has the same name and parameter types as the " +
                     $"standard library's '{Signature(routine: standard)}', which every file sees without an import. A " +
                     $"call to '{routine.Name}' could mean either one. Give your routine another name.",
            location: location);
    }

    /// <summary>Whether <paramref name="routine"/> is a library routine every file sees: a free routine of module
    /// <c>System</c>, a module under it or a module of the language's prelude (Mielia's <c>IO/Console</c>), written in a
    /// library file and not <c>secret</c>.</summary>
    internal bool IsStandardRoutineSeenEverywhere(RoutineInfo routine)
    {
        if (routine.OwnerType != null || routine.IsSynthesized || routine.Recovery != null ||
            routine.Visibility == VisibilityModifier.Secret || routine.Module is not { } module ||
            !_registry.IsStandardLibraryFile(filePath: routine.Location?.FileName))
        {
            return false;
        }

        // A module path is written with `/` and may be kept with `.`.
        string path = module.Replace(oldChar: '.', newChar: '/');
        return path == "System" || path.StartsWith(value: "System/", comparisonType: StringComparison.Ordinal) ||
               _registry.CompilationRules.PreludeImports.Any(predicate: prelude =>
                   prelude.Module == path && (prelude.Symbols == null || prelude.Symbols.Contains(value: routine.Name)));
    }

    /// <summary>A routine's name and parameters as they are written: <c>stop(code: S32)</c>.</summary>
    private static string Signature(RoutineInfo routine)
    {
        return $"{routine.Name}({string.Join(separator: ", ", values: routine.Parameters.Select(selector: p => $"{p.Name}: {p.Type.Name}"))})";
    }

    /// <summary>The library routine every file sees that takes the same parameter types as <paramref name="routine"/>
    /// and has its name, or null.</summary>
    private RoutineInfo? FindStandardRoutineLike(RoutineInfo routine)
    {
        foreach (RoutineInfo candidate in _registry.GetRoutinesNamed(name: routine.Name, requireLive: false))
        {
            if (!IsStandardRoutineSeenEverywhere(routine: candidate) ||
                candidate.Parameters.Count != routine.Parameters.Count)
            {
                continue;
            }

            bool same = true;
            for (int i = 0; i < routine.Parameters.Count && same; i++)
            {
                same = RoutineInfo.GetTypeIdentity(type: candidate.Parameters[i].Type) ==
                       RoutineInfo.GetTypeIdentity(type: routine.Parameters[i].Type);
            }

            if (same)
            {
                return candidate;
            }
        }

        return null;
    }
}
