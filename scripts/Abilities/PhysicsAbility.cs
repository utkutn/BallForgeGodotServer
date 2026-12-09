#nullable enable

using Godot;
using System;
using System.Collections.Generic;

public sealed class PhysicsAbility : IBallAbility
{
    public bool ActivateOnStop { get; }
    public float Push { get; }
    public bool Pull { get; }
    public float Bounce { get; }
    public float PushResist { get; }
    public bool SoftImpact { get; }
    public float SpeedMultiplier { get; }
    public float WeightMultiplier { get; }
    public float GravityMultiplier { get; }
    public float PullRadius { get; }
    public float AreaOfEffect { get; }
    public bool StoreImpact { get; }
    public float ReleaseMultiplier { get; }

    public PhysicsAbility(float push, bool pull, float bounce, float pushResist, bool softImpact, bool activateOnStop,
        float speedMultiplier = 1f, float weightMultiplier = 1f, float gravityMultiplier = 1f,
        float pullRadius = 0f, bool storeImpact = false, float releaseMultiplier = 1f, float areaOfEffect = 0f)
    {
        Push = push;
        Pull = pull;
        Bounce = bounce;
        PushResist = pushResist;
        SoftImpact = softImpact;
        ActivateOnStop = activateOnStop;
        SpeedMultiplier = speedMultiplier;
        WeightMultiplier = weightMultiplier;
        GravityMultiplier = gravityMultiplier;
        PullRadius = pullRadius;
        StoreImpact = storeImpact;
        ReleaseMultiplier = releaseMultiplier;
        AreaOfEffect = areaOfEffect;
    }

    public void Execute(PoolBall owner, PoolBall? target = null)
    {
        if (target == null)
            return;

        if (PullRadius > 0f)
        {
            foreach (Node node in owner.GetTree().GetNodesInGroup("balls"))
            {
                if (node is not PoolBall ball || ball == owner)
                    continue;
                int ownerTeam = owner.HasMeta("team_id") ? (int)owner.GetMeta("team_id") : -1;
                int team = ball.HasMeta("team_id") ? (int)ball.GetMeta("team_id") : -1;
                if (team == ownerTeam || owner.GlobalPosition.DistanceTo(ball.GlobalPosition) > PullRadius)
                    continue;
                if (ball.BallAbility is DefenseAbility ballDefense && (ballDefense.Sturdy || ballDefense.Block))
                    continue;
                float resistance = ball.BallAbility is PhysicsAbility pa ? Math.Clamp(pa.PushResist, 0f, 1f) : 0f;
                Vector2 direction = (owner.GlobalPosition - ball.GlobalPosition).Normalized();
                float cushion = ball.BallAbility is DefenseAbility ballGuard && ballGuard.SoftImpact ? 0.5f : 1f;
                ball.ApplyCentralImpulse(direction * 120f * (1f - resistance) * cushion);
            }
        }

        if (Pull && PullRadius <= 0f)
            ApplyImpulse(owner, target, (owner.GlobalPosition - target.GlobalPosition).Normalized() * 120f);

        var affected = new List<PoolBall>();
        if (AreaOfEffect > 0f)
        {
            int ownerTeam = owner.HasMeta("team_id") ? (int)owner.GetMeta("team_id") : -1;
            foreach (Node node in owner.GetTree().GetNodesInGroup("balls"))
            {
                if (node is not PoolBall ball || ball == owner)
                    continue;
                int team = ball.HasMeta("team_id") ? (int)ball.GetMeta("team_id") : -1;
                if (team != ownerTeam && owner.GlobalPosition.DistanceTo(ball.GlobalPosition) <= AreaOfEffect)
                    affected.Add(ball);
            }
        }
        if (!affected.Contains(target))
            affected.Add(target);

        bool releaseStoredImpact = StoreImpact;
        foreach (PoolBall victim in affected)
        {
            if (victim.BallAbility is DefenseAbility victimDefense && (victimDefense.Sturdy || victimDefense.Block))
                continue;

            Vector2 direction = (victim.GlobalPosition - owner.GlobalPosition).Normalized();
            if (Push > 0f)
                ApplyImpulse(owner, victim, direction * Push * 80f);
            if (Bounce > 0f)
                ApplyImpulse(owner, victim, new Vector2(0, -Bounce * 60f));
            if (SoftImpact)
                victim.SetMeta("bounce_override", 1);

            if (releaseStoredImpact && owner.HasMeta("stored_impact"))
            {
                float storedImpact = (float)owner.GetMeta("stored_impact");
                if (storedImpact > 0f)
                {
                    ApplyImpulse(owner, victim, direction * storedImpact * ReleaseMultiplier);
                    owner.SetMeta("stored_impact", 0f);
                    releaseStoredImpact = false;
                }
            }
        }
    }

    private static void ApplyImpulse(PoolBall owner, PoolBall target, Vector2 impulse)
    {
        if (target.BallAbility is DefenseAbility targetDefense && (targetDefense.Sturdy || targetDefense.Block))
            return;
        float resistance = target.BallAbility is PhysicsAbility targetPhysics
            ? Math.Clamp(targetPhysics.PushResist, 0f, 1f)
            : 0f;
        float cushion = target.BallAbility is DefenseAbility softGuard && softGuard.SoftImpact ? 0.5f : 1f;
        target.ApplyCentralImpulse(impulse * (1f - resistance) * cushion);
    }
}