#nullable enable

using Godot;

public sealed class DefenseAbility : IBallAbility
{
    public bool ActivateOnStop { get; }
    public int Shield { get; }
    public bool Invulnerable { get; }
    public float Reflect { get; }
    public bool Block { get; }
    public int Threshold { get; }
    public int Reduction { get; }
    public bool Sturdy { get; }
    public bool FloatOnWater { get; }
    public bool SoftImpact { get; }

    public DefenseAbility(int shield, bool invulnerable, float reflect, bool activateOnStop,
        bool block = false, int threshold = 0, int reduction = 0, bool sturdy = false, bool floatOnWater = false, bool softImpact = false)
    {
        Shield = shield;
        Invulnerable = invulnerable;
        Reflect = reflect;
        ActivateOnStop = activateOnStop;
        Block = block;
        Threshold = threshold;
        Reduction = reduction;
        Sturdy = sturdy;
        FloatOnWater = floatOnWater;
        SoftImpact = softImpact;
    }

    public void Execute(PoolBall owner, PoolBall? target = null)
    {
        if (!owner.HasMeta("health"))
            return;

        if (Shield > 0)
        {
            int currentShield = owner.HasMeta("shield") ? (int)owner.GetMeta("shield") : 0;
            owner.SetMeta("shield", currentShield + Shield);
            GD.Print($"[ABILITY] {owner.Name} DefenseAbility grants {Shield} shield. Total shield: {owner.GetMeta("shield")}.");
        }

        if (Invulnerable)
        {
            owner.SetMeta("invulnerable", 1);
            GD.Print($"[ABILITY] {owner.Name} DefenseAbility sets invulnerable flag.");
        }

        if (Reflect > 0f)
        {
            owner.SetMeta("reflect", Reflect);
            GD.Print($"[ABILITY] {owner.Name} DefenseAbility enables {Reflect * 100}% reflect.");
        }
    }

    public int ModifyIncomingDamage(int damage)
    {
        if (Block || (Threshold > 0 && damage < Threshold))
            return 0;
        int adjusted = System.Math.Max(0, damage - Reduction);
        return SoftImpact ? (int)System.Math.Ceiling(adjusted * 0.5f) : adjusted;
    }
}