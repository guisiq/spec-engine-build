namespace SpecEngine;

/// <summary>Projects legacy manifests into the v2 graph contract without changing legacy contract inputs.</summary>
public static class LegacyManifestAdapter
{
    public static bool IsLegacy(Manifest manifest) =>
        (manifest.RoleSets is null or { Length: 0 }) &&
        (manifest.Graphs is null or { Length: 0 }) &&
        (manifest.Objectives is null or { Length: 0 });

    public static Manifest Adapt(Manifest manifest)
    {
        if (!IsLegacy(manifest)) return manifest;
        var writerTools = ToolBroker.Names;
        var readerTools = writerTools.Where(name => name != "files.write").ToArray();
        var roles = manifest.Roles?.ToDictionary(role => role.Role, role => role) ?? [];
        RoleDefinition CreateRole(Role id, RoleCapability[] capabilities, string[] tools)
        {
            var direct = roles.GetValueOrDefault(id);
            var fallback = id switch { Role.Repairer => roles.GetValueOrDefault(Role.Implementer), Role.Analyst => roles.GetValueOrDefault(Role.Architect), _ => null };
            var settings = direct ?? fallback;
            var model = settings?.Model;
            if (string.IsNullOrWhiteSpace(model)) model = manifest.Model;
            if (string.IsNullOrWhiteSpace(model)) model = "mai-code-2";
            return new(id.ToString(), capabilities, tools, "agent-result-v3", model,
                settings?.Escalation, settings?.MaxAiCredits, settings?.Experimental ?? false);
        }

        var roleSet = new RoleSetDefinition(DefaultGraph.RoleSetId,
        [
            CreateRole(Role.Implementer, [RoleCapability.Read, RoleCapability.Write, RoleCapability.Verify], writerTools),
            CreateRole(Role.Repairer, [RoleCapability.Read, RoleCapability.Write, RoleCapability.Verify], writerTools),
            CreateRole(Role.Reviewer, [RoleCapability.Read, RoleCapability.Verify], readerTools),
            CreateRole(Role.Architect, [RoleCapability.Read, RoleCapability.Propose], readerTools),
            CreateRole(Role.Analyst, [RoleCapability.Read, RoleCapability.Propose], readerTools),
        ]);
        var required = manifest.Verification.Where(item => item.Required).ToArray();
        var fast = required.Where(item => item.Stage == GateStage.Fast).Select(item => item.Id).ToArray();
        var declaredHeavy = required.Where(item => item.Stage == GateStage.Heavy).Select(item => item.Id).ToArray();
        if (fast.Length == 0) fast = required.Select(item => item.Id).ToArray();
        var heavy = declaredHeavy.Length == 0 ? fast : declaredHeavy;
        var middleware = manifest.Middleware ??
        [
            new("credit-floor"), new("minimal-prompt"), new("tool-compaction"),
            new("invariant-verifier"), new("cooperative-deadline"), new("clean-worktree"),
        ];
        return manifest with { RoleSets = [roleSet], Graphs = [DefaultGraph.Definition(fast, heavy, declaredHeavy.Length > 0)], Middleware = middleware };
    }
}
