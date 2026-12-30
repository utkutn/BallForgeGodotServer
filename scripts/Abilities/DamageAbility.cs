#nullable enable

using Godot;
using System;
using System.Collections.Generic;

public sealed class DamageAbility : IBallAbility
{
    public bool ActivateOnStop { get; }
    public int Value { get; }
    public int AreaOfEffect { get; }
    public int Duration { get; }
    public bool Pierce { get; }
    public string Effect { get; }
    public float ExecuteThreshold { get; }
    public int Lifesteal { get; }
    public float SlowPercent { get; }
    public int SlowShots { get; }

    public DamageAbility(int value, int aoe, int duration, bool pierce, bool activateOnStop, string effect = "", float executeThreshold = 0f, int lifesteal = 0, float slowPercent = 0f, int slowShots = 1)
    {
        Value = value;
        AreaOfEffect = aoe;
        Duration = duration;
        Pierce = pierce;
        ActivateOnStop = activateOnStop;
        Effect = effect ?? string.Empty;
        ExecuteThreshold = executeThreshold;
        Lifesteal = lifesteal;
        SlowPercent = slowPercent;
        SlowShots = slowShots;
    }

    public void Execute(PoolBall owner, PoolBall? target = null)
    {
        if (target != null)
        {
            if (Duration <= 1)
            {
                ApplyDamage(owner, target, Value, Pierce);
                return;
            }

            for (int i = 0; i < Duration; i++)
            {
                int tickIndex = i;
                int tickDamage = Value / Duration + (tickIndex < Value % Duration ? 1 : 0);
                owner.GetTree().CreateTimer(1.0f * (tickIndex + 1)).Timeout += () =>
                {
                    if (GodotObject.IsInstanceValid(target))
                        ApplyDamage(owner, target, tickDamage, Pierce);
                };
            }
            return;
        }

        var enemies = GetEnemiesInArea(owner);
        AbilityLogger.Log(owner, "DamageAbility", "TARGET_SCAN",
            $"AOE Radius: {AreaOfEffect}; Damage: {Value}; EnemiesFound: {enemies.Count}");

        if (enemies.Count == 0)
        {
            AbilityLogger.Log(owner, "DamageAbility", "NO_TARGETS",
                $"No enemy ball found within AOE radius {AreaOfEffect}");
            return;
        }

        GD.Print($"[ABILITY] {owner.Name} DamageAbility triggers on-stop AOE for {enemies.Count} targets.");

        if (Duration <= 1)
        {
            foreach (var enemy in enemies)
            {
                ApplyDamage(owner, enemy, Value, Pierce);
            }
            return;
        }

        for (int i = 0; i < Duration; i++)
        {
            int tickIndex = i;
            int tickDamage = Value / Duration + (tickIndex < Value % Duration ? 1 : 0);
            owner.GetTree().CreateTimer(1.0f * (tickIndex + 1)).Timeout += () =>
            {
                var targets = GetEnemiesInArea(owner);
                foreach (var enemy in targets)
                    ApplyDamage(owner, enemy, tickDamage, Pierce);
            };
        }
    }

    private List<PoolBall> GetEnemiesInArea(PoolBall owner)
    {
        var enemies = new List<PoolBall>();
        var allBalls = owner.GetTree().GetNodesInGroup("balls");
        foreach (var node in allBalls)
        {
            if (node is PoolBall ball && ball != owner)
            {
                int teamId = ball.HasMeta("team_id") ? (int)ball.GetMeta("team_id") : -1;
                int ownerTeam = owner.HasMeta("team_id") ? (int)owner.GetMeta("team_id") : -1;
                if (teamId == ownerTeam) continue;

                if (owner.GlobalPosition.DistanceTo(ball.GlobalPosition) <= Math.Max(AreaOfEffect, 1))
                {
                    enemies.Add(ball);
                }
            }
        }
        return enemies;
    }

    private void ApplyDamage(PoolBall owner, PoolBall target, int damage, bool pierce)
    {
        if (!target.HasMeta("health"))
        {
            AbilityLogger.Log(owner, "DamageAbility", "SKIPPED",
                $"Target: {target.Name}, Reason: missing health metadata");
            return;
        }

        if (target == owner)
            return;

        int ownerTeam = owner.HasMeta("team_id") ? (int)owner.GetMeta("team_id") : -1;
        int targetTeam = target.HasMeta("team_id") ? (int)target.GetMeta("team_id") : -1;
        if (ownerTeam == targetTeam)
            return;

        if (target.HasMeta("invulnerable") && (int)target.GetMeta("invulnerable") > 0 && !pierce)
        {
            AbilityLogger.Log(owner, "DamageAbility", "BLOCKED",
                $"Target: {target.Name}, Reason: invulnerable");
            GD.Print($"[ABILITY] {owner.Name} DamageAbility blocked by invulnerability on {target.Name}.");
            return;
        }

        int targetHealthBefore = (int)target.GetMeta("health");
        int targetMaxHealth = target.HasMeta("max_health") ? (int)target.GetMeta("max_health") : targetHealthBefore;
        if (ExecuteThreshold > 0f && targetMaxHealth > 0 && targetHealthBefore / (float)targetMaxHealth <= ExecuteThreshold)
        {
            target.SetMeta("health", 0);
            SyncTargetState(target);
            return;
        }

        if (target.BallAbility is DefenseAbility targetDefense)
        {
            damage = targetDefense.ModifyIncomingDamage(damage);
            if (damage <= 0)
                return;
        }
        int remainingDamage = damage;
        bool bypassShield = pierce || CounterRules.HasEffect(owner, target, "ignore_shield");
        if (!bypassShield)
        {
            int shield = target.HasMeta("shield") ? (int)target.GetMeta("shield") : 0;
            if (shield > 0)
            {
                if (shield >= remainingDamage)
                {
                    target.SetMeta("shield", shield - remainingDamage);
                    remainingDamage = 0;
                }
                else
                {
                    remainingDamage -= shield;
                    target.SetMeta("shield", 0);
                }
            }
        }

        if (remainingDamage > 0)
        {
            int currentHealth = (int)target.GetMeta("health");
            target.SetMeta("health", currentHealth - remainingDamage);
            AbilityLogger.Log(owner, "DamageAbility", "APPLIED",
                $"Target: {target.Name}, HP Damage: {remainingDamage}, New HP: {target.GetMeta("health")}, Remaining Shield: {(target.HasMeta("shield") ? (int)target.GetMeta("shield") : 0)}");
            GD.Print($"[ABILITY] {owner.Name} DamageAbility deals {remainingDamage} damage to {target.Name}. New health: {target.GetMeta("health")}.");
        }
        else
        {
            AbilityLogger.Log(owner, "DamageAbility", "ABSORBED",
                $"Target: {target.Name}, Remaining Shield: {(target.HasMeta("shield") ? (int)target.GetMeta("shield") : 0)}");
            GD.Print($"[ABILITY] {owner.Name} DamageAbility was absorbed by {target.Name}'s shield.");
        }

        if (Lifesteal > 0 && targetHealthBefore > 0)
        {
            int dealtToHealth = Math.Max(0, targetHealthBefore - (int)target.GetMeta("health"));
            if (dealtToHealth > 0 && owner.HasMeta("health"))
            {
                int ownerHealth = (int)owner.GetMeta("health");
                int ownerMaxHealth = owner.HasMeta("max_health") ? (int)owner.GetMeta("max_health") : ownerHealth + Lifesteal;
                owner.SetMeta("health", Math.Min(ownerMaxHealth, ownerHealth + Lifesteal));
                SyncTargetState(owner);
            }
        }

        SyncTargetState(target);
    }

    private void SyncTargetState(PoolBall target)
    {
        var clientNode = target.GetTree().Root.FindChild("Client", true, false) as Node;
        if (clientNode == null)
            return;

        int health = target.HasMeta("health") ? (int)target.GetMeta("health") : 0;
        int shield = target.HasMeta("shield") ? (int)target.GetMeta("shield") : 0;
        clientNode.Rpc("SyncBallStatsWithShield", target.Name, health, shield);

        if (health <= 0)
        {
            target.QueueFree();
            clientNode.Rpc("RemoveBall", target.Name);
            clientNode.Rpc("PlayBallExplosion", target.Name);
            var serverNode = target.GetTree().Root.FindChild("Server", true, false) as Server;
            serverNode?.CallDeferred(nameof(Server.CheckWinCondition));
        }
    }
}
