using Builder.Diagnostics;
using Builder.Tokenizer;
using SyntaxTree;
using TypeModel.Enums;
using TypeModel.Types;
using Builder.Verification.Scopes;
using TypeModel.Symbols;

namespace Builder.Verification;

/// <summary>
/// Pattern analysis for when/is expressions.
/// </summary>
public sealed partial class SemanticVerifier
{
    #region Pattern Analysis

    /// <summary>Whether the <c>when</c> being analyzed matches a value read from a viewed place, so the names its
    /// patterns bind read it there (see <see cref="ViewedValues"/>).</summary>
    private bool _viewedWhenSubject;

    /// <summary>Whether <paramref name="expression"/> is read from a viewed place, with the names viewed bindings give.
    /// The <c>me</c> of a <c>@readonly</c> routine is a viewed place too: that routine promises to change nothing
    /// reachable from <c>me</c>, as a <c>Viewing</c> does.</summary>
    private bool IsViewedHere(Expression? expression)
    {
        return _registry.Rules.ChecksAccessTokens && ViewedValues.IsViewed(expression: expression,
            isViewedName: name => name == "me"
                ? ViewedValues.MeIsViewed(routine: _currentRoutine)
                : _registry.CurrentScope.LookupVariable(name: name)?.IsViewedBinding == true);
    }

    /// <summary>
    /// Declares a pattern binding variable, checking for shadowing of variables in outer scopes.
    /// </summary>
    private void DeclarePatternVariable(string name, TypeSymbol type, SourceLocation location,
        bool isLoopVariable = false)
    {
        // Check if this name exists in a parent scope (shadowing)
        Scope? parent = _registry.CurrentScope.Parent;
        if (parent?.LookupVariable(name: name) != null)
        {
            ReportError(code: SemanticDiagnosticCode.IdentifierShadowing,
                message:
                $"Pattern variable '{name}' shadows an existing variable in an outer scope.",
                location: location);
        }

        // Still declare the variable even if shadowing, to avoid cascading errors. A new binding of a name holds a
        // value again, whatever an earlier `steal` did to a variable of that name.
        _registry.DeclareVariable(name: name, type: type, location: location, isLoopVariable: isLoopVariable,
            isViewedBinding: _viewedWhenSubject);
        _deadrefVariables.Remove(item: name);
    }

    private void AnalyzePattern(Pattern pattern, TypeSymbol matchedType)
    {
        switch (pattern)
        {
            case LiteralPattern:
                // Literal patterns don't bind variables
                break;

            case IdentifierPattern id:
                // Bind the matched value to the identifier
                DeclarePatternVariable(name: id.Name, type: matchedType, location: id.Location);
                break;

            case TypePattern typePat:
                HandleTypePattern(typePat: typePat, matchedType: matchedType);
                break;

            case NegatedTypePattern negated:
                // `isnot T` checks (and resolves) T exactly like `is T`, sharing its TypeExpression; it binds
                // nothing.
                HandleTypePattern(typePat: new TypePattern(Type: negated.Type,
                        VariableName: null,
                        Bindings: null,
                        Location: negated.Location),
                    matchedType: matchedType);
                break;

            case WildcardPattern:
                // Wildcards don't bind variables
                break;

            case VariantPattern variant:
                // Handle variant case matching - look up case from matched type
                AnalyzeVariantPattern(pattern: variant, matchedType: matchedType);
                break;

            case GuardPattern guard:
                HandleGuardPattern(guard: guard, matchedType: matchedType);
                break;

            case ElsePattern elsePat:
                if (elsePat.VariableName != null)
                {
                    DeclarePatternVariable(name: elsePat.VariableName,
                        type: matchedType,
                        location: elsePat.Location);
                }

                break;

            case NonePattern:
            case CrashablePattern:
                // These don't bind variables directly
                break;

            case DestructuringPattern destruct:
                AnalyzeDestructuringPattern(pattern: destruct, sourceType: matchedType);
                break;

            case TypeDestructuringPattern typeDestruct:
                AnalyzeTypeDestructuringPattern(pattern: typeDestruct);
                break;

            case ExpressionPattern exprPat:
                HandleExpressionPattern(exprPat: exprPat);
                break;

            case ComparisonPattern cmp when matchedType is ChoiceTypeSymbol:
                // Choice case matching in a when-arm uses `== CASE` / `!= CASE` (discriminant equality).
                // Ordering (`<`, `<=`, …) has no meaning on a choice.
                if (cmp.Operator is not (TokenType.Equal or TokenType.NotEqual))
                {
                    ReportError(code: SemanticDiagnosticCode.ArithmeticOnChoiceType,
                        message:
                        $"Operator '{cmp.Operator}' cannot match a choice case. Use '== CASE' / '!= CASE'.",
                        location: cmp.Location);
                    break;
                }

                foreach (Expression value in cmp.AllValues)
                {
                    _ = AnalyzeExpression(expression: value, expectedType: matchedType);
                }

                break;

            case ComparisonPattern cmp:
                // `== 0 =>` / `< 0x20u32 =>`: the value is compared against the subject, so it takes the
                // subject's type (a bare literal conforms to it, like any other comparison operand).
                // Left unanalyzed, the literal reached the emitter untyped once `when` was lowered.
                foreach (Expression value in cmp.AllValues)
                {
                    _ = AnalyzeExpression(expression: value, expectedType: matchedType);
                }

                break;
        }
    }

    /// <summary>
    /// Analyzes a <see cref="TypePattern"/> ('is None' / 'is CASE' / 'is Type'), dispatching to the
    /// None, choice-case, and flags-member special cases before the general type-compatibility path.
    /// </summary>
    private void HandleTypePattern(TypePattern typePat, TypeSymbol matchedType)
    {
        // None is a keyword, not a registered type — handle it directly
        if (typePat.Type.Name == "None")
        {
            HandleNoneTypePattern(typePat: typePat, matchedType: matchedType);
            return;
        }

        // Choice case pattern: 'is NORTH' or 'is Direction.NORTH'
        // When the matched type is a choice, check if the identifier is a case name
        // before attempting type resolution (which would fail for case names).
        if (matchedType is ChoiceTypeSymbol choiceForIs)
        {
            HandleChoiceCaseTypePattern(typePat: typePat, choiceForIs: choiceForIs);
            return;
        }

        // Flags member pattern: 'is READ' when matched type is a flags type.
        // Single-flag tests are parsed as TypePattern by the parser.
        if (matchedType is FlagsTypeSymbol flagsForIs)
        {
            HandleFlagsMemberTypePattern(typePat: typePat, flagsForIs: flagsForIs);
            return;
        }

        TypeSymbol patternType = ResolveType(typeExpr: typePat.Type);

        // `is @Node` names the case of a variant that keeps a `@Node` link: the name it binds holds that link.
        if (Declaration.ImplicitToken.LinkArm(target: matchedType, source: patternType) is { } linkArm)
        {
            patternType = linkArm;
            typePat.Type.ResolvedType = linkArm;
        }

        // A stored value of a protocol (or a token on one, an element a `for` hands out) holds a value of one of the
        // types that obey it.
        if (Declaration.TypeRegistry.DispatchedProtocol(type: ValueTokenTarget(type: matchedType) ?? matchedType) is
            { } storedProtocol)
        {
            HandleStoredProtocolTypePattern(typePat: typePat, protocol: storedProtocol, patternType: patternType);
            return;
        }

        // A protocol named as the type of a carried value (`is Unknown as result` on a `Check`) is the stored value a
        // result of the protocol is.
        if (patternType is ProtocolTypeSymbol)
        {
            patternType = _typeResolver.StoredValueType(type: patternType);
            typePat.Type.ResolvedType = patternType;
        }

        // Check type compatibility between matched type and pattern type
        if (patternType is not ErrorTypeSymbol && matchedType is not ErrorTypeSymbol &&
            !IsTypePatternCompatible(matchedType: matchedType, patternType: patternType))
        {
            ReportError(code: SemanticDiagnosticCode.PatternTypeMismatch,
                message:
                $"Type pattern 'is {patternType.Name}' can never match a value of type '{matchedType.Name}'.",
                location: typePat.Location);
        }

        if (typePat.VariableName != null)
        {
            typePat.BoundType = patternType;
            DeclarePatternVariable(name: typePat.VariableName,
                type: patternType,
                location: typePat.Location);
        }

        // Process destructuring bindings if present
        if (typePat.Bindings is { Count: > 0 })
        {
            foreach (DestructuringBinding binding in typePat.Bindings)
            {
                TypeSymbol memberVariableType = LookupMemberVariableType(type: patternType,
                    memberVariableName: binding.MemberVariableName);

                if (binding.NestedPattern != null)
                {
                    AnalyzePattern(pattern: binding.NestedPattern,
                        matchedType: memberVariableType);
                }
                else if (binding.BindingName != null)
                {
                    DeclarePatternVariable(name: binding.BindingName,
                        type: memberVariableType,
                        location: binding.Location);
                }
            }
        }
    }

    /// <summary>
    /// <c>is T as b</c> on a stored value of a protocol: <c>T</c> must obey the protocol, and <c>b</c> is the value as a
    /// <c>T</c>: a write token on a Revare entity (the place keeps the entity, as an element read gives one), a copy
    /// of a record, a Mielia entity's handle.
    /// </summary>
    private void HandleStoredProtocolTypePattern(TypePattern typePat, ProtocolTypeSymbol protocol,
        TypeSymbol patternType)
    {
        if (patternType is ErrorTypeSymbol)
        {
            return;
        }

        bool keepable = Declaration.TypeRegistry.IsUnknownProtocol(protocol: protocol)
            ? Declaration.TypeRegistry.KeepsAsUnknown(type: Unroamed(type: patternType))
            : patternType.Category is TypeCategory.Record or TypeCategory.Entity or TypeCategory.Crashable;
        if (!keepable || Declaration.TypeRegistry.DispatchedProtocol(type: patternType) != null ||
            !ImplementsProtocol(type: Unroamed(type: patternType), protocolName: protocol.Name))
        {
            ReportError(code: SemanticDiagnosticCode.PatternTypeMismatch,
                message: $"'is {Unroamed(type: patternType).Name}' can never match here: the value is one of the types " +
                         $"that obey '{protocol.Name}', and '{Unroamed(type: patternType).Name}' doesn't. Name a type " +
                         $"that has the routines of '{protocol.Name}'.",
                location: typePat.Location);
            if (typePat.VariableName != null)
            {
                DeclarePatternVariable(name: typePat.VariableName, type: ErrorTypeSymbol.Instance,
                    location: typePat.Location);
            }

            return;
        }

        if (typePat.Bindings is { Count: > 0 })
        {
            ReportError(code: SemanticDiagnosticCode.PatternTypeMismatch,
                message: $"An 'is {patternType.Name}' arm on a value of '{protocol.Name}' binds the whole value with " +
                         "'as', not its member variables. Write 'as' and a name, then read the member variables " +
                         "from it.",
                location: typePat.Location);
            return;
        }

        if (typePat.VariableName == null)
        {
            return;
        }

        TypeSymbol bound = patternType;
        if (patternType is EntityTypeSymbol && _registry.LookupType(name: Declaration.RuntimeContract.Modifying) is
                { } modifyingDef)
        {
            bound = _registry.GetOrCreateResolution(genericDef: modifyingDef, typeArguments: [patternType]);
        }

        typePat.BoundType = bound;
        DeclarePatternVariable(name: typePat.VariableName, type: bound, location: typePat.Location);
    }

    /// <summary>
    /// Validates an 'is None' type pattern against the matched type — legal only on carrier/variant types.
    /// </summary>
    private void HandleNoneTypePattern(TypePattern typePat, TypeSymbol matchedType)
    {
        bool allowsNone = matchedType is ErrorTypeSymbol || IsMaybeType(type: matchedType) ||
                          // A Check is a variant without an absent arm.
                          matchedType is VariantTypeSymbol && GetCarrierBaseName(type: matchedType) != "Check"
                          // A `Result[None]` (void-success crashable) is matched on its None success arm
                          // by `is None` — Ok(None) | Crashable. None is the void success value.
                          // Only valid when the success type argument is itself None — `Result[S32]`'s
                          // success arm is S32, so `is None` there is still a mismatch.
                          || matchedType is CrashableTypeSymbol ||
                          GetCarrierBaseName(type: matchedType) == "Check" &&
                          matchedType is RecordTypeSymbol { TypeArguments: [{ Name: "None" }, ..] };
        if (!allowsNone)
        {
            ReportError(code: SemanticDiagnosticCode.PatternTypeMismatch,
                message:
                $"Type pattern 'is None' can only match Optional[T] or a variant type — not '{matchedType.Name}'.",
                location: typePat.Location);
        }
    }

    /// <summary>
    /// Validates an 'is CASE' type pattern against a choice type — the case must exist and may not
    /// bind variables or destructure.
    /// </summary>
    private void HandleChoiceCaseTypePattern(TypePattern typePat, ChoiceTypeSymbol choiceForIs)
    {
        string? choiceCaseName =
            ExtractChoiceCaseFromTypePattern(typePat: typePat, choice: choiceForIs);
        if (choiceCaseName != null)
        {
            // `is` no longer matches a choice case — case matching is `==` / `!=`.
            ReportError(code: SemanticDiagnosticCode.ArithmeticOnChoiceType,
                message:
                $"'is' cannot match a choice case '{choiceCaseName}'. Use '== {choiceCaseName}' / '!= {choiceCaseName}'.",
                location: typePat.Location);
            return;
        }

        // Not a valid case name — report specific error
        ReportError(code: SemanticDiagnosticCode.ChoiceCaseNotFound,
            message:
            $"Choice type '{choiceForIs.Name}' does not have a case named '{typePat.Type.Name}'.",
            location: typePat.Location);
    }

    /// <summary>
    /// Validates an 'is FLAG' type pattern against a flags type — the flag must be a member or a
    /// same-flags-typed variable (subset check); it may not bind variables or destructure.
    /// </summary>
    private void HandleFlagsMemberTypePattern(TypePattern typePat, FlagsTypeSymbol flagsForIs)
    {
        string flagName = typePat.Type.Name;
        // `is` matches a type, never flags: a flags test is a call on the flags value.
        if (flagsForIs.Members.Any(predicate: m => m.Name == flagName) ||
            _registry.CurrentScope.LookupVariable(name: flagName)?.Type is FlagsTypeSymbol vf &&
            vf.Name == flagsForIs.Name)
        {
            ReportError(code: SemanticDiagnosticCode.ArithmeticOnFlagsType,
                message:
                $"'is' matches a type, and '{flagName}' is a flag. Test flags with a call on the flags value: " +
                $"'.has({flagName})' or '.lacks({flagName})', written as the arm's condition.",
                location: typePat.Location);
            return;
        }

        ReportError(code: SemanticDiagnosticCode.FlagsMemberNotFound,
            message: $"Flags type '{flagsForIs.Name}' does not have a member named '{flagName}'.",
            location: typePat.Location);
    }

    /// <summary>
    /// Analyzes a guard pattern: the inner pattern, then the guard expression (which must be bool).
    /// </summary>
    private void HandleGuardPattern(GuardPattern guard, TypeSymbol matchedType)
    {
        // First analyze the inner pattern
        AnalyzePattern(pattern: guard.InnerPattern, matchedType: matchedType);
        // Then analyze the guard expression (must be bool)
        TypeSymbol guardType = AnalyzeExpression(expression: guard.Guard);
        if (!IsBoolType(type: guardType))
        {
            ReportError(code: SemanticDiagnosticCode.PatternGuardNotBool,
                message: "Guard expression must be boolean.",
                location: guard.Guard.Location);
        }
    }

    /// <summary>
    /// Analyzes an expression pattern — the expression must be boolean.
    /// </summary>
    private void HandleExpressionPattern(ExpressionPattern exprPat)
    {
        TypeSymbol exprType = AnalyzeExpression(expression: exprPat.Expression);
        if (!IsBoolType(type: exprType))
        {
            ReportError(code: SemanticDiagnosticCode.ExpressionPatternNotBool,
                message: "Expression pattern must be boolean.",
                location: exprPat.Location);
        }
    }


    private void AnalyzeDestructuringPattern(DestructuringPattern pattern, TypeSymbol sourceType)
    {
        for (int position = 0; position < pattern.Bindings.Count; position++)
        {
            DestructuringBinding binding = pattern.Bindings[index: position];
            TypeSymbol memberVariableType = ErrorTypeSymbol.Instance;

            // `var (a, b) = pair` binds a tuple by position, the i-th name to `item{i}` (what
            // ControlFlowLoweringPass lowers it to, whatever the names). User code reaches here already
            // lowered, but a stdlib body is analyzed before that lowering, so the positional form must be
            // typed here too. The parser fills MemberVariableName with the binding name, so it is ignored.
            if (sourceType is TupleTypeSymbol tuple && position < tuple.ElementTypes.Count)
            {
                memberVariableType = tuple.ElementTypes[index: position];
            }
            // Get member variable type from source type
            else if (binding.MemberVariableName != null && sourceType is RecordTypeSymbol record)
            {
                memberVariableType = record
                                    .LookupMemberVariable(
                                         memberVariableName: binding.MemberVariableName)
                                   ?.Type ?? ErrorTypeSymbol.Instance;
            }
            else if (binding.MemberVariableName != null && sourceType is EntityTypeSymbol entity)
            {
                memberVariableType = entity
                                    .LookupMemberVariable(
                                         memberVariableName: binding.MemberVariableName)
                                   ?.Type ?? ErrorTypeSymbol.Instance;
            }

            if (binding.NestedPattern != null)
            {
                // Handle nested destructuring
                AnalyzePattern(pattern: binding.NestedPattern, matchedType: memberVariableType);
            }
            else if (binding.BindingName != null)
            {
                DeclarePatternVariable(name: binding.BindingName,
                    type: memberVariableType,
                    location: binding.Location);
            }
        }
    }

    /// <summary>
    /// Analyzes a variant pattern, looking up the case type from the matched variant/mutant type.
    /// </summary>
    /// <param name="pattern">The variant pattern to analyze.</param>
    /// <param name="matchedType">The type being matched against.</param>
    private void AnalyzeVariantPattern(VariantPattern pattern, TypeSymbol matchedType)
    {
        // Get the members from the matched type
        List<VariantMemberInfo>? members = matchedType switch
        {
            VariantTypeSymbol variant => variant.Members,
            _ => null
        };

        if (members == null)
        {
            ReportError(code: SemanticDiagnosticCode.VariantPatternOnNonVariant,
                message:
                $"Cannot match variant pattern against non-variant type '{matchedType.Name}'.",
                location: pattern.Location);
            // Still declare bindings with error type to avoid cascading errors
            DeclareBindingsWithErrorType(bindings: pattern.Bindings);
            return;
        }

        // Find the matching member by case name (type name or "None")
        VariantMemberInfo? matchedMember =
            members.FirstOrDefault(predicate: m => m.Name == pattern.CaseName);
        if (matchedMember == null)
        {
            ReportError(code: SemanticDiagnosticCode.VariantCaseNotFound,
                message:
                $"Variant type '{matchedType.Name}' does not have a member type '{pattern.CaseName}'.",
                location: pattern.Location);
            DeclareBindingsWithErrorType(bindings: pattern.Bindings);
            return;
        }

        // Bind the payload if present
        if (pattern.Bindings is not { Count: > 0 })
        {
            return;
        }

        if (matchedMember.IsNone)
        {
            ReportError(code: SemanticDiagnosticCode.VariantCaseNoPayload,
                message: "Variant member 'None' has no payload to destructure.",
                location: pattern.Location);
            return;
        }

        BindVariantPayload(pattern: pattern, payloadType: matchedMember.Type!);
    }

    /// <summary>
    /// Binds a variant pattern's payload: a single anonymous binding binds directly to the payload
    /// type, while multiple / named bindings destructure it via member-variable lookup.
    /// </summary>
    private void BindVariantPayload(VariantPattern pattern, TypeSymbol payloadType)
    {
        // Caller guarantees Bindings is non-empty (checked before calling), but the field is
        // nullable — guard here so subsequent indexing is clean.
        if (pattern.Bindings == null)
        {
            return;
        }

        // For a single binding without member variable name, bind directly to the payload
        if (pattern.Bindings.Count == 1 && pattern.Bindings[index: 0].MemberVariableName == null)
        {
            DestructuringBinding binding = pattern.Bindings[index: 0];
            if (binding.NestedPattern is { } nestedPattern)
            {
                AnalyzePattern(pattern: nestedPattern, matchedType: payloadType);
            }
            else if (binding.BindingName != null)
            {
                DeclarePatternVariable(name: binding.BindingName,
                    type: payloadType,
                    location: binding.Location);
            }
        }
        else
        {
            // Multiple bindings - payload must be a record/entity type
            foreach (DestructuringBinding binding in pattern.Bindings)
            {
                TypeSymbol memberVariableType = LookupMemberVariableType(type: payloadType,
                    memberVariableName: binding.MemberVariableName);

                if (binding.NestedPattern != null)
                {
                    AnalyzePattern(pattern: binding.NestedPattern,
                        matchedType: memberVariableType);
                }
                else if (binding.BindingName != null)
                {
                    DeclarePatternVariable(name: binding.BindingName,
                        type: memberVariableType,
                        location: binding.Location);
                }
            }
        }
    }

    /// <summary>
    /// Analyzes a type destructuring pattern, looking up member variable types from the target type.
    /// </summary>
    /// <param name="pattern">The type destructuring pattern to analyze.</param>
    private void AnalyzeTypeDestructuringPattern(TypeDestructuringPattern pattern)
    {
        TypeSymbol targetType = ResolveType(typeExpr: pattern.Type);

        foreach (DestructuringBinding binding in pattern.Bindings)
        {
            TypeSymbol memberVariableType = LookupMemberVariableType(type: targetType,
                memberVariableName: binding.MemberVariableName);

            if (binding.NestedPattern != null)
            {
                AnalyzePattern(pattern: binding.NestedPattern, matchedType: memberVariableType);
            }
            else if (binding.BindingName != null)
            {
                DeclarePatternVariable(name: binding.BindingName,
                    type: memberVariableType,
                    location: binding.Location);
            }
        }
    }

    /// <summary>
    /// Looks up a member variable type from a type. Returns ErrorTypeSymbol if not found.
    /// </summary>
    private static TypeSymbol LookupMemberVariableType(TypeSymbol type, string? memberVariableName)
    {
        if (memberVariableName == null)
        {
            return ErrorTypeSymbol.Instance;
        }

        return type switch
        {
            RecordTypeSymbol record => record
                                    .LookupMemberVariable(memberVariableName: memberVariableName)
                                   ?.Type ?? ErrorTypeSymbol.Instance,
            EntityTypeSymbol entity => entity
                                    .LookupMemberVariable(memberVariableName: memberVariableName)
                                   ?.Type ?? ErrorTypeSymbol.Instance,
            _ => ErrorTypeSymbol.Instance
        };
    }

    /// <summary>
    /// Declares bindings with error type to prevent cascading errors.
    /// </summary>
    private void DeclareBindingsWithErrorType(List<DestructuringBinding>? bindings)
    {
        if (bindings == null)
        {
            return;
        }

        foreach (string bindingName in bindings.Select(selector: b => b.BindingName)
                                               .OfType<string>())
        {
            _registry.DeclareVariable(name: bindingName, type: ErrorTypeSymbol.Instance);
        }
    }

    /// <summary>
    /// Checks if a type pattern can potentially match a value of the given matched type.
    /// Returns true if the match is possible, false if provably impossible.
    /// </summary>
    private bool IsTypePatternCompatible(TypeSymbol matchedType, TypeSymbol patternType)
    {
        // Same type - always compatible
        if (matchedType.Name == patternType.Name)
        {
            return true;
        }

        // If either is a type parameter, we can't know at analysis time
        if (matchedType.Category == TypeCategory.TypeParameter ||
            patternType.Category == TypeCategory.TypeParameter)
        {
            return true;
        }

        // If matched type is a protocol, any concrete type could conform
        if (matchedType.Category == TypeCategory.Protocol)
        {
            return true;
        }

        // Carrier types (Optional<T>, Check<T>) can be matched against any type/protocol
        if (IsCarrierType(type: matchedType))
        {
            return true;
        }

        // Variant: `is <MemberType>` matches if MemberType is one of the variant's members
        // or of a variant held inside it (`is Deposit` on an `Event` that holds `Command`).
        if (matchedType is VariantTypeSymbol variantMatched &&
            (VariantHasMemberOfType(variant: variantMatched, patternType: patternType) ||
             variantMatched.HolderOf(type: patternType) != null))
        {
            return true;
        }

        // If pattern type is a protocol, check if matched type implements it
        if (patternType.Category == TypeCategory.Protocol)
        {
            return ImplementsProtocol(type: matchedType, protocolName: patternType.Name);
        }

        // IsAssignableTo in either direction covers subtyping
        return IsAssignableTo(source: matchedType, target: patternType) ||
               IsAssignableTo(source: patternType, target: matchedType);
    }

    /// <summary>
    /// Returns true when any member of <paramref name="variant"/> carries the given <paramref name="patternType"/>
    /// by name or full name — used by <see cref="IsTypePatternCompatible"/> to determine whether an
    /// <c>is MemberType</c> pattern can ever match the variant.
    /// </summary>
    private static bool VariantHasMemberOfType(VariantTypeSymbol variant, TypeSymbol patternType)
    {
        return variant.Members.Any(predicate: m =>
            m.Type != null && (m.Type.Name == patternType.Name ||
                               m.Type.FullName == patternType.FullName));
    }

    #endregion

    #region Exhaustiveness Checking

    /// <summary>
    /// Result of exhaustiveness analysis.
    /// </summary>
    private readonly record struct ExhaustivenessResult(
        bool IsExhaustive,
        List<string> MissingCases);

    /// <summary>
    /// Checks whether the given when clauses exhaustively cover all cases of the matched type.
    /// </summary>
    private static ExhaustivenessResult CheckExhaustiveness(List<WhenClause> clauses,
        TypeSymbol matchedType)
    {
        // If any clause is a catch-all pattern, it's always exhaustive
        if (clauses.Any(predicate: clause =>
                clause.Pattern is WildcardPattern or ElsePattern or IdentifierPattern))
        {
            return new ExhaustivenessResult(IsExhaustive: true, MissingCases: []);
        }

        if (matchedType is ChoiceTypeSymbol choice)
        {
            return CheckChoiceExhaustiveness(clauses: clauses, choice: choice);
        }

        if (matchedType is VariantTypeSymbol variant)
        {
            return CheckVariantExhaustiveness(clauses: clauses,
                members: variant.Members,
                typeName: variant.Name);
        }

        if (IsCarrierType(type: matchedType))
        {
            return CheckErrorHandlingExhaustiveness(clauses: clauses, carrierType: matchedType);
        }

        if (matchedType is FlagsTypeSymbol)
        {
            // #129: Flags when always requires else — too many combinations to exhaustively check
            return new ExhaustivenessResult(IsExhaustive: false, MissingCases: ["else"]);
        }

        if (matchedType.Name == "Bool")
        {
            return CheckBoolExhaustiveness(clauses: clauses);
        }

        return new ExhaustivenessResult(IsExhaustive: false, MissingCases: []);
    }

    /// <summary>
    /// Checks whether all cases of a choice type are covered by <c>== CASE</c> arms.
    /// </summary>
    private static ExhaustivenessResult CheckChoiceExhaustiveness(List<WhenClause> clauses,
        ChoiceTypeSymbol choice)
    {
        // `== RED, GREEN =>` covers both cases it lists.
        var coveredCases = clauses
                          .SelectMany(selector: clause => clause.Pattern is ComparisonPattern { MoreValues.Count: > 0 } several
                               ? several.AllValues.Select(selector: v => ExtractChoiceCaseName(
                                   pattern: several with { Value = v, MoreValues = [] }, choice: choice))
                               : [ExtractChoiceCaseName(pattern: clause.Pattern, choice: choice)])
                          .OfType<string>()
                          .ToHashSet();

        var missingCases = choice.Cases
                                 .Where(predicate: c => !coveredCases.Contains(item: c.Name))
                                 .Select(selector: c => c.Name)
                                 .ToList();

        return new ExhaustivenessResult(IsExhaustive: missingCases.Count == 0,
            MissingCases: missingCases);
    }

    /// <summary>
    /// The choice case an arm matches: a <c>== CASE</c> arm (<c>== Color.RED</c>, or <c>== RED</c>) names it. An
    /// <c>is CASE</c> arm is an error of its own (a choice case is matched with <c>==</c>), and counts as the case
    /// it names so the <c>when</c> is not reported a second time as missing it. Returns null for any other arm (a
    /// guarded arm may fall through, so it covers nothing).
    /// </summary>
    private static string? ExtractChoiceCaseName(Pattern pattern, ChoiceTypeSymbol choice)
    {
        string? caseName = pattern switch
        {
            ComparisonPattern { Operator: TokenType.Equal, Value: MemberExpression
            {
                Object: IdentifierExpression owner, MemberName: var member
            } } when owner.Name == choice.Name || owner.ResolvedType?.FullName == choice.FullName => member,
            ComparisonPattern { Operator: TokenType.Equal, Value: IdentifierExpression { Name: var bare } } => bare,
            TypePattern typePattern => ExtractChoiceCaseFromTypePattern(typePat: typePattern, choice: choice),
            _ => null
        };
        return caseName != null && choice.Cases.Any(predicate: c => c.Name == caseName)
            ? caseName
            : null;
    }

    /// <summary>
    /// Extracts the choice case name from a TypePattern when the matched type is a choice.
    /// Handles both shorthand (NORTH) and qualified (Direction.NORTH) forms.
    /// Returns null if the pattern doesn't match any case.
    /// </summary>
    private static string? ExtractChoiceCaseFromTypePattern(TypePattern typePat,
        ChoiceTypeSymbol choice)
    {
        string name = typePat.Type.Name;

        // Qualified form: Direction.NORTH -> extract "NORTH" if prefix matches choice name
        if (name.Contains(value: '.'))
        {
            int dotIndex = name.LastIndexOf(value: '.');
            string prefix = name[..dotIndex];
            string casePart = name[(dotIndex + 1)..];

            if (prefix == choice.Name && choice.Cases.Any(predicate: c => c.Name == casePart))
            {
                return casePart;
            }

            return null;
        }

        // Shorthand form: NORTH -> match directly against choice cases
        if (choice.Cases.Any(predicate: c => c.Name == name))
        {
            return name;
        }

        return null;
    }


    /// <summary>
    /// Checks whether all member types of a variant are covered.
    /// The parser creates TypePattern for variant matching (is S64, is None),
    /// not VariantPattern.
    /// </summary>
    private static ExhaustivenessResult CheckVariantExhaustiveness(List<WhenClause> clauses,
        List<VariantMemberInfo> members, string typeName)
    {
        var coveredMembers = clauses.Select(selector: clause =>
                                         ExtractVariantMemberName(pattern: clause.Pattern,
                                             typeName: typeName))
                                    .OfType<string>()
                                    .ToHashSet();
        // A type pattern resolved to a type covers the member of that type: a generic arm (`List[S64]`) is
        // spelled with its arguments, which the bare pattern name leaves out.
        var coveredTypes = clauses.Select(selector: clause => PatternFacts.IsConditional(pattern: clause.Pattern)
                                       ? null
                                       : (clause.Pattern as TypePattern)?.Type.ResolvedType?.FullName)
                                  .OfType<string>()
                                  .ToHashSet();

        // A member that is itself a variant is also covered by arms that name its own types (`is Deposit`, `is Withdraw`
        // cover `Command`), and when only some of them are named, the ones left are what is missing.
        var missingMembers = members.SelectMany(selector: m => MissingVariantArms(member: m,
                                         coveredNames: coveredMembers,
                                         coveredTypes: coveredTypes))
                                    .ToList();

        return new ExhaustivenessResult(IsExhaustive: missingMembers.Count == 0,
            MissingCases: missingMembers);
    }

    /// <summary>The arms <paramref name="member"/> still needs: none when an arm names it, or, for a member that is a
    /// variant some of whose types are named, the types of it that no arm names.</summary>
    private static IEnumerable<string> MissingVariantArms(VariantMemberInfo member, HashSet<string> coveredNames,
        HashSet<string> coveredTypes)
    {
        if (coveredNames.Contains(item: member.Name) ||
            member.Type != null && coveredTypes.Contains(item: member.Type.FullName))
        {
            return [];
        }

        if (member.Type is VariantTypeSymbol held && held.Members.Count > 0)
        {
            List<string> inner = held.Members.SelectMany(selector: m => MissingVariantArms(member: m,
                                          coveredNames: coveredNames,
                                          coveredTypes: coveredTypes))
                                     .ToList();
            if (inner.Count < held.Members.Count)
            {
                return inner;
            }
        }

        return [member.Name];
    }

    /// <summary>
    /// Extracts the variant member type name from a pattern.
    /// Handles TypePattern with bare type names (is S64) or dotted (is Value.S64),
    /// as well as VariantPattern (if ever created).
    /// </summary>
    private static string? ExtractVariantMemberName(Pattern pattern, string typeName)
    {
        if (PatternFacts.IsConditional(pattern: pattern))
        {
            return null;
        }

        switch (pattern)
        {
            case TypePattern typePat:
            {
                string name = typePat.Type.Name;

                // Dotted form: "Value.S64" -> extract "S64"
                if (name.StartsWith(value: typeName + ".",
                        comparisonType: StringComparison.Ordinal))
                {
                    return name[(typeName.Length + 1)..];
                }

                // Bare form: "S64" or "None" — matches against member type names
                if (!name.Contains(value: '.'))
                {
                    return name;
                }

                return null;
            }
            case VariantPattern variant:
                return variant.CaseName;
            default:
                return null;
        }
    }

    /// <summary>
    /// Checks whether Optional/Check error handling types are exhaustively matched.
    /// </summary>
    private static ExhaustivenessResult CheckErrorHandlingExhaustiveness(List<WhenClause> clauses,
        TypeSymbol carrierType)
    {
        bool hasAbsent = false;
        bool hasCrashableCatchAll = false;
        bool hasValue = false;

        foreach (Pattern pattern in clauses.Select(selector: clause => clause.Pattern))
        {
            if (IsAbsentPattern(pattern: pattern, carrierType: carrierType))
            {
                hasAbsent = true;
            }
            else if (IsCrashableCatchAll(pattern: pattern))
            {
                // Only generic 'is Crashable e' counts as catch-all, not specific error types (#89)
                hasCrashableCatchAll = true;
            }
            else if (!IsNonePattern(pattern: pattern) && pattern is not CrashablePattern &&
                     !IsHeldTypeArm(pattern: pattern, carrierType: carrierType))
            {
                // Any other pattern (type check, literal, etc.) counts as value arm
                hasValue = true;
            }
        }

        // Arms that name the types a variant T holds (`is Deposit`, `is Withdraw` for `Optional[Command]`) take the
        // value only together: every type T holds must be named.
        if (!hasValue && carrierType.TypeArguments is [VariantTypeSymbol carried] &&
            clauses.Any(predicate: c => IsHeldTypeArm(pattern: c.Pattern, carrierType: carrierType)))
        {
            ExhaustivenessResult held = CheckVariantExhaustiveness(
                clauses: clauses.Where(predicate: c => IsHeldTypeArm(pattern: c.Pattern, carrierType: carrierType))
                                .ToList(),
                members: carried.Members,
                typeName: carried.Name);
            hasValue = held.IsExhaustive;
        }

        List<string> missing = CollectCarrierMissingCases(
            carrierBaseName: GetCarrierBaseName(type: carrierType),
            hasAbsent: hasAbsent,
            hasCrashableCatchAll: hasCrashableCatchAll,
            hasValue: hasValue);

        return new ExhaustivenessResult(IsExhaustive: missing.Count == 0, MissingCases: missing);
    }

    /// <summary>An unguarded <c>is X</c> arm on a carrier whose <c>T</c> is a variant, where <c>X</c> is one of the types T
    /// holds rather than T itself.</summary>
    private static bool IsHeldTypeArm(Pattern pattern, TypeSymbol carrierType)
    {
        return !PatternFacts.IsConditional(pattern: pattern) &&
               pattern is TypePattern { Type.ResolvedType: { } armType } &&
               carrierType.TypeArguments is [VariantTypeSymbol carried] &&
               armType.FullName != carried.FullName &&
               armType is not CrashableTypeSymbol &&
               (carried.FindMember(type: armType) != null || carried.HolderOf(type: armType) != null);
    }

    /// <summary>
    /// Computes the missing arms for a carrier type given which arm kinds were seen: Optional needs
    /// None + value, Check needs Crashable + value.
    /// </summary>
    private static List<string> CollectCarrierMissingCases(string? carrierBaseName, bool hasAbsent,
        bool hasCrashableCatchAll, bool hasValue)
    {
        var missing = new List<string>();

        switch (carrierBaseName)
        {
            case "Optional":
                if (!hasAbsent)
                {
                    missing.Add(item: "None");
                }

                if (!hasValue)
                {
                    missing.Add(item: "value");
                }

                break;
            case "Check":
                if (!hasCrashableCatchAll)
                {
                    missing.Add(item: Builder.Declaration.RuntimeContract.Crashables);
                }

                if (!hasValue)
                {
                    missing.Add(item: "value");
                }

                break;
        }

        return missing;
    }

    /// <summary>
    /// Checks whether both true and false are covered by literal patterns.
    /// </summary>
    private static ExhaustivenessResult CheckBoolExhaustiveness(List<WhenClause> clauses)
    {
        bool hasTrue = false;
        bool hasFalse = false;

        foreach (Pattern pattern in clauses.Select(selector: clause => clause.Pattern))
        {
            if (pattern is LiteralPattern { LiteralType: TokenType.True })
            {
                hasTrue = true;
            }
            else if (pattern is LiteralPattern { LiteralType: TokenType.False })
            {
                hasFalse = true;
            }
        }

        var missing = new List<string>();
        if (!hasTrue)
        {
            missing.Add(item: "true");
        }

        if (!hasFalse)
        {
            missing.Add(item: "false");
        }

        return new ExhaustivenessResult(IsExhaustive: missing.Count == 0, MissingCases: missing);
    }

    /// <summary>
    /// Produces a string key from a pattern for duplicate detection.
    /// Returns null for patterns that cannot be meaningfully compared (identifiers, wildcards, else).
    /// </summary>
    private static string? GetPatternKey(Pattern pattern)
    {
        return GetPatternKeys(pattern: pattern).FirstOrDefault();
    }

    /// <summary>
    /// Every key an arm covers, so two arms that test the same thing share one (`1 =>` and `== 1 =>`, or `== 1, 2 =>`
    /// and `== 2 =>`). A comparison arm with a literal value covers that value for `==`, and the whole comparison
    /// (`&lt; 5`) for the other operators.
    /// </summary>
    private static List<string> GetPatternKeys(Pattern pattern)
    {
        if (PatternFacts.IsConditional(pattern: pattern))
        {
            return [];
        }

        if (pattern is ComparisonPattern comparison)
        {
            return comparison.AllValues
                             .OfType<LiteralExpression>()
                             .Select(selector: literal => comparison.Operator == TokenType.Equal
                                 ? $"literal:{literal.Value}"
                                 : $"compare:{comparison.Operator}:{literal.Value}")
                             .ToList();
        }

        string? key = pattern switch
        {
            LiteralPattern lit => $"literal:{lit.Value}",
            TypePattern tp => $"type:{tp.Type.Name}",
            VariantPattern vp => $"variant:{vp.CaseName}",
            NonePattern => "none",
            CrashablePattern => "crashable",
            // Identifier, wildcard, else, guard, expression patterns are not deduplicated
            _ => null
        };
        return key is null ? [] : [key];
    }

    /// <summary>
    /// The one type an <c>else as name</c> arm gives its name: what is left of <paramref name="matchedType"/> after the
    /// unguarded arms before it. A <c>Optional</c> is its value or <c>None</c>, a <c>Check</c> is its value or the caught
    /// error (every crashable together counts as one type), a variant is its member types, and anything else is
    /// itself. When more than one type is left, reports RV-S359 and returns null.
    /// </summary>
    private TypeSymbol? ResolveElseRemainder(ElsePattern elsePat, TypeSymbol matchedType,
        IEnumerable<WhenClause> priorClauses)
    {
        TypeSymbol crashables = ResolveType(typeExpr: new TypeExpression(
            Name: Builder.Declaration.RuntimeContract.Crashables,
            GenericArguments: null,
            Location: elsePat.Location));
        TypeSymbol noneType = _registry.LookupType(name: "None") ?? ErrorTypeSymbol.Instance;
        List<Pattern> prior = priorClauses.Select(selector: c => c.Pattern)
                                          .Where(predicate: p => !PatternFacts.IsConditional(pattern: p))
                                          .ToList();

        var left = new List<TypeSymbol>();
        string? carrier = GetCarrierBaseName(type: matchedType);
        if (carrier != null && matchedType.TypeArguments is [var valueType, ..])
        {
            bool valueTaken = prior.Any(predicate: p => p is TypePattern tp && !IsNonePattern(pattern: p) &&
                                                         IsSameType(a: tp.Type.ResolvedType ??
                                                                       _registry.LookupType(name: tp.Type.Name),
                                                             b: valueType));
            if (!valueTaken)
            {
                left.Add(item: valueType);
            }

            if (carrier == MaybeTypeName && !prior.Any(predicate: IsNonePattern))
            {
                left.Add(item: noneType);
            }

            if (carrier == "Check" && !prior.Any(predicate: IsCrashableCatchAll))
            {
                left.Add(item: crashables);
            }
        }
        else if (matchedType is VariantTypeSymbol variant)
        {
            var taken = prior.Select(selector: p => ResolveVariantArm(pattern: p, variant: variant))
                             .Where(predicate: m => m != null)
                             .Select(selector: m => m!.Name)
                             .ToHashSet();
            foreach (VariantMemberInfo member in variant.Members.Where(predicate: m => !taken.Contains(item: m.Name)))
            {
                TypeSymbol memberType = member.Type is CrashableTypeSymbol
                    ? crashables
                    : member.Type ?? noneType;
                if (!left.Any(predicate: t => IsSameType(a: t, b: memberType)))
                {
                    left.Add(item: memberType);
                }
            }
        }
        else
        {
            left.Add(item: matchedType);
        }

        if (left.Count <= 1)
        {
            return left.FirstOrDefault() ?? matchedType;
        }

        ReportError(code: SemanticDiagnosticCode.ElseBindsSeveralTypes,
            message: $"'else as {elsePat.VariableName}' would hold one of {left.Count} types " +
                     $"({string.Join(separator: ", ", values: left.Select(selector: t => t.Name))}), so " +
                     $"'{elsePat.VariableName}' has no one type. Write an arm for each of them, or write 'else' " +
                     "without a name.",
            location: elsePat.Location);
        return null;
    }

    private static bool IsSameType(TypeSymbol? a, TypeSymbol? b)
    {
        return a != null && b != null && (ReferenceEquals(objA: a, objB: b) || a.FullName == b.FullName);
    }

    #endregion
}
