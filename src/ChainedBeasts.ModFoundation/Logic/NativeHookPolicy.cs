using System;

namespace ChainedBeasts.ModFoundation.Logic;

/// <summary>Known unsafe native targets on the inspected build. A managed wrapper does not prove a unique native body.</summary>
public static class NativeHookPolicy
{
    // Charged-weapon wrappers share a native body and conditionally call Weapon.Attack,
    // which has its own unique observed body. Observe that base call instead.
    public static bool ObserveWeaponMethod(string declaringType, string method) =>
        (method != "Attack" || declaringType is not ("WeaponCharge" or "WeaponAxeCharge")) &&
        // In 1.2.0 this override is a ret shared with hundreds of unrelated no-ops.
        (method != "AttackEffect" || declaringType != "WeaponFlamethrower");

    public static void RequireSafe(string declaringType, string method)
    {
        if (declaringType == "Projectile" && method == "OnDespawn")
            throw new InvalidOperationException("Projectile.OnDespawn is a folded native no-op (ret); detouring it can intercept unrelated empty methods. Use the inspected nontrivial OnDestroy path and launch-generation invalidation.");
        if (!ObserveWeaponMethod(declaringType, method))
            throw new InvalidOperationException("This weapon wrapper is merged with other native methods; observe its unique gameplay path instead of installing a shared detour.");
    }
}
