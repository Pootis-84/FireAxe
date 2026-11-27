namespace FireAxe;

/// <summary>
/// Another enabled addon of the same priority ships at least one of this addon's files, so which
/// one the engine reads is undefined.
/// </summary>
public class AddonConflictProblem(AddonNode addon) : AddonProblem(addon)
{
}
