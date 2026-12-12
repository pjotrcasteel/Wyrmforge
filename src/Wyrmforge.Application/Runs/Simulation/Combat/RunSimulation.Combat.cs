using Wyrmforge.Domain.Combat.Dragons;
using Wyrmforge.Domain.Combat.Enemies;
using Wyrmforge.Domain.Combat.Geometry;
using Wyrmforge.Domain.Combat.Modifiers;
using Wyrmforge.Domain.Combat.Projectiles;
using Wyrmforge.Domain.Combat.Statuses;
using Wyrmforge.Domain.Combat.Stats;
using Wyrmforge.Domain.Combat.Targets;
using Wyrmforge.Domain.Spells;
using Wyrmforge.Domain.Spells.Synergies;

namespace Wyrmforge.Application.Runs.Simulation;

public sealed partial class RunSimulation
{
    private void UpdateProjectiles(double delta, double width, double height)
    {
        for (var index = projectiles.Count - 1; index >= 0; index--)
        {
            var projectile = projectiles[index];
            var destination = projectile.Position + projectile.Velocity * delta;
            if (arenaEnvironment is not null && arenaEnvironment.TryProjectileCollision(projectile.Position, destination,
                width, height, projectile.Radius, out var contact))
            {
                // A wall contact is visual feedback only: no enemy hit, damage, status,
                // chain, splash, experience or reward can be fabricated by this branch.
                arenaEnvironment.TryDamageProp(contact, width, height, projectile.Radius, projectile.Damage);
                RegisterElementalImpact(contact, projectile.Spell, projectile.Rank, projectile.Combination, projectile.Surge);
                ApplyFireballTerrainImpact(contact, projectile, projectile.Position);
                projectiles.RemoveAt(index);
                continue;
            }
            projectile.Position = destination;
        }
        projectiles.RemoveAll(projectile => !IsOnScreen(projectile.Position, width, height, 80));
    }

    private void UpdateLightning(double delta)
    {
        foreach (var trace in lightning) trace.Life -= delta;
        lightning.RemoveAll(trace => trace.Life <= 0);
    }

    private void ResolveProjectileHits()
    {
        HashSet<ProjectileState>? consumed = null;
        List<ProjectileState>? spawned = null;
        foreach (var projectile in projectiles)
        {
            var target = FirstCollidingTarget(projectile.Position, projectile.Radius, projectile.IgnoredTargetId);
            if (target is null) continue;
            hitCount++;
            var damage = projectile.Damage;
            var interactions = ResolveStatusInteractions(projectile.Spell, target);
            if (interactions.Count > 0) RecordReaction();
            foreach (var interaction in interactions) damage *= interaction.DamageMultiplier;
            var detonation = PassiveEffectResolver.ResolveDetonation(passiveProfile, hitCount);
            if (detonation is not null) damage *= detonation.DamageMultiplier;
            if (passiveProfile.AbsoluteZero && target.Statuses.Has(CombatStatusId.Frozen)) damage *= PassiveEffectResolver.AbsoluteZeroDamageMultiplier;

            RegisterElementalImpact(target.Position, projectile.Spell, projectile.Rank, projectile.Combination, projectile.Surge);
            ApplyFireballTerrainImpact(target.Position, projectile);
            RegisterBurningGround(projectile, target.Position);
            RegisterFrostNova(projectile, target.Position, target.Id);
            var spawnedForHit = projectile.ChainsLeft > 0 ? spawned ??= [] : null;
            // The source point sits one second back along the flight path, so the shield reads where the shot came from.
            var shield = ShieldMultiplier(target, projectile.Position - projectile.Velocity, damage);
            var killed = DamageTarget(target, damage * shield, projectile, spawnedForHit);
            if (detonation is not null) SplashWithFeedback(target.Position, damage, detonation.Radius, target.Id, projectile.Spell);
            ApplyDragonEssenceImpactEffects(target, damage, ref killed);
            if (!killed) ApplyProjectileStatus(projectile, target);
            if (!killed) ApplyHitRules(projectile.Spell, target);

            if (projectile.SplashRadius > 0) SplashWithFeedback(target.Position, damage * 0.4, projectile.SplashRadius, target.Id, projectile.Spell);
            foreach (var interaction in interactions)
            {
                if (interaction.SplashRadius > 0 && interaction.SplashDamageMultiplier > 0 && TrySpendReactionEvent())
                {
                    SplashWithFeedback(target.Position, damage * interaction.SplashDamageMultiplier, interaction.SplashRadius, target.Id, projectile.Spell);
                }
            }
            if (passiveProfile.Wildfire) SplashWithFeedback(target.Position, damage * 0.35, passiveProfile.Volcanic ? 90 : 64, target.Id, projectile.Spell);

            if (projectile.Spell == SpellId.ArcaneOrb)
            {
                arcaneHitCount++;
                if (build.Synergies.Contains(SynergyId.ArcaneConduit) && arcaneHitCount % 4 == 0 && TrySpendReactionEvent())
                {
                    RecordReaction();
                    CastChainLightning(1, target.Position, 0.55, 1);
                }
            }
            if (!projectile.ContinueAfterHit(target.Id)) (consumed ??= []).Add(projectile);
        }
        if (consumed is not null) projectiles.RemoveAll(consumed.Contains);
        if (spawned is not null) projectiles.AddRange(spawned);
    }

    private void ApplyHitRules(SpellId spellId, ICombatTarget target)
    {
        var spell = SpellCatalog.Get(spellId);
        var rules = ResolveBuildRules(new CombatRuleContext(CombatRuleTrigger.Hit, hitCount, spellId, spell.School, target.Statuses));
        var statusApplied = false;
        foreach (var rule in rules)
        {
            if (rule.Effect is not ApplyStatusRuleEffect statusEffect) continue;
            ApplyStatus(target, statusEffect.Status, statusEffect.DurationSeconds);
            statusApplied = true;
        }
        if (!statusApplied && passiveProfile.DeepFreeze && hitCount % PassiveEffectResolver.DeepFreezeHitInterval == 0)
        {
            ApplyFreeze(target, PassiveEffectResolver.DeepFreezeDurationSeconds);
        }
    }

    // Preserve the four-argument entry point: existing run/test tooling invokes it through reflection.
    private bool DamageTarget(ICombatTarget target, double damage, ProjectileState? source = null, List<ProjectileState>? spawned = null) =>
        DamageTargetWithFeedback(target, damage, source, spawned);

    private bool DamageTargetWithFeedback(ICombatTarget target, double damage, ProjectileState? source = null,
        List<ProjectileState>? spawned = null, SpellId? spellId = null, bool periodic = false, bool empowered = false,
        string? feedbackFlavor = null)
    {
        if (target.Health <= 0 || damage <= 0) return false;
        if (target is DragonState protectedDragon)
        {
            if (!CanTargetActiveDragon) return false;
            if (dragonHuntState.TryStartPhaseBreakForDamage(protectedDragon.Health, damage, protectedDragon.MaxHealth))
            {
                var healthBeforeBreak = protectedDragon.Health;
                protectedDragon.Health = protectedDragon.MaxHealth * 0.5;
                RegisterDamageNumber(target, Math.Max(0, healthBeforeBreak - protectedDragon.Health),
                    source?.Spell ?? spellId, finisher: false, empowered: source?.Surge == true || empowered,
                    periodic: periodic, flavor: feedbackFlavor);
                RegisterTargetHit(protectedDragon);
                BeginDragonPhaseBreak(protectedDragon);
                return false;
            }
        }

        if (target is EnemyState transforming && IsTransforming(transforming)) return false;
        if (target is EnemyState { Kind: EnemyKind.Reliquary } && reliquaryWards.Count > 0) damage *= ReliquaryWardedDamageMultiplier;
        if (target is EnemyState { Kind: EnemyKind.ReliquaryOfGlass } glassTarget)
        {
            if (crystalWards.Count > 0) damage *= GlassWardedDamageMultiplier;
            TryBreakGlassVeil(glassTarget);
        }
        // Phase gate (Hades' bosses, Monster Hunter's topple): no burst skips the crack. Overflow past half health is discarded;
        // reaching half health starts the stagger at once (below), and the stagger itself is a free damage window.
        if (target is EnemyState { BellWarden: { Cracked: false, Phase: not BellWardenPhase.Crack } } gated)
            damage = Math.Min(damage, Math.Max(0, gated.Health - gated.MaxHealth * BellWardenBehaviorState.CrackHealthFraction));
        if (target is EnemyState { WinterBell: { DeepWinter: false, Phase: not BellOfWinterPhase.Rime } } riming)
            damage = Math.Min(damage, Math.Max(0, riming.Health - riming.MaxHealth * BellOfWinterBehaviorState.RimeHealthFraction));
        if (target is EnemyState frostDefended) damage = ApplyFrostDefenses(frostDefended, damage);
        if (damage <= 0)
        {
            RegisterTargetHit(target);
            return false;
        }
        var shatters = source is not null && FrostShatter.Triggers(source.Spell, target.Statuses.Has(CombatStatusId.Frozen));
        var healthBeforeHit = target.Health;
        target.Health -= damage;
        RegisterDamageNumber(target, Math.Min(healthBeforeHit, damage), source?.Spell ?? spellId,
            target.Health <= 0, source?.Surge == true || empowered, periodic, feedbackFlavor);
        if (target is EnemyState { BellWarden: { } bell } cracking && bell.TryBeginCrack(cracking.Health, cracking.MaxHealth)) BeginBellWardenCrack(cracking);
        if (target is EnemyState { WinterBell: { } winter } rimed && winter.TryBeginRime(rimed.Health, rimed.MaxHealth)) BeginWinterRime();
        if (target is DragonState { Definition.Id: DragonId.Ashfang } hurtAshfang && hurtAshfang.Health > 0) AshfangTakesDamage(hurtAshfang, Math.Min(healthBeforeHit, damage));
        RegisterTargetHit(target);
        if (target.Health > 0) return false;
        QueueSynergyKill(target, source);

        switch (target)
        {
            case EnemyState { Kind: EnemyKind.Reliquary or EnemyKind.ReliquaryWard or EnemyKind.ReliquaryOfGlass or EnemyKind.CrystalWard } rite:
                ResolveReliquaryDeath(rite);
                break;
            case EnemyState { Kind: EnemyKind.GlassFalseForm } falseForm:
                // The wrong body: it breaks like glass and pays nothing.
                RegisterEnemyDeath(falseForm);
                glassFalseForms.Remove(falseForm);
                break;
            case EnemyState { Kind: EnemyKind.MirrorDouble } reflection:
                // A false image breaks like glass: no kill, no payout, no record.
                RegisterEnemyDeath(reflection);
                break;
            case EnemyState { Kind: EnemyKind.BellWarden or EnemyKind.BellOfWinter } warden:
                ResolveBellWardenDeath(warden);
                break;
            case EnemyState defeatedEnemy:
                var creditKill = !defeatedEnemy.Revived && CreditEncounterKill();
                if (creditKill) RecordControlledKill(defeatedEnemy);
                RegisterEnemyDeath(defeatedEnemy);
                RegisterSupportDeath(defeatedEnemy);
                RegisterFrostDeath(defeatedEnemy);
                if (creditKill)
                {
                    kills++;
                    RecordEnemyKill(defeatedEnemy.Kind);
                }
                QueueRelicDefeatBursts(defeatedEnemy);
                var baseScore = 100 + (int)(elapsed * 2);
                if (creditKill) AwardEncounterScore((int)(baseScore * depthState.ScoreMultiplier));
                // A raised Ashling already paid out and counted toward the node; its second death is worth nothing extra.
                if (defeatedEnemy.Revived) break;
                // Normal Fire-region foes occasionally leave physical minor crafting loot.
                // The enemy id is stable: this does not perturb the combat spawn/random stream.
                if (creditKill && mapState.EncounterActive && defeatedEnemy.Kind is EnemyKind.Ashling or EnemyKind.AshSlinger &&
                    defeatedEnemy.Id % 3 == 0)
                    arenaEnvironment?.SpawnMaterialPickup(defeatedEnemy.Position, arenaWidth, arenaHeight, "EmberResidue");
                // Elites carry Rare salvage only where the Hunt tier allows Rare drops (Fire Tier 2 and up).
                if (creditKill && mapState.EncounterActive && defeatedEnemy.IsElite && HuntDrops(Wyrmforge.Domain.Progression.Loot.LootRarity.Rare))
                    arenaEnvironment?.SpawnMaterialPickup(defeatedEnemy.Position, arenaWidth, arenaHeight, "Emberglass");
                // From Fire Tier 3 an elite also carries Epic Wyrmcinder; the watchtower shows which roads hide one.
                if (creditKill && mapState.EncounterActive && defeatedEnemy.IsElite && HuntDrops(Wyrmforge.Domain.Progression.Loot.LootRarity.Epic))
                    arenaEnvironment?.SpawnMaterialPickup(defeatedEnemy.Position + new Vector2D(14, 6), arenaWidth, arenaHeight, "Wyrmcinder");
                var enemyExperience = ResolveEliteDefeat(defeatedEnemy, EnemyCatalog.Get(defeatedEnemy.Kind).ThreatCost, creditKill);
                if (creditKill) experienceShards.Drop(defeatedEnemy.Position, enemyExperience);
                RegisterMapEncounterKill();
                RegisterDepthTrialKill();
                break;
            case DragonState defeatedDragon:
                DefeatDragon(defeatedDragon);
                break;
            default:
                throw new InvalidOperationException($"Unsupported combat target type {target.GetType().Name}.");
        }

        if (shatters && target is EnemyState shattered) Shatter(shattered.Position, FrostShatter.Damage(shattered.MaxHealth), shattered.Id);
        if (source is not null && source.ChainsLeft > 0 && spawned is not null) ChainFrom(target.Position, source, spawned);
        return true;
    }

    // Keep the original method callable by encounter tests and map scripts.
    private void Splash(Vector2D position, double damage, double radius, int ignoreId) =>
        SplashWithFeedback(position, damage, radius, ignoreId, null);

    private void SplashWithFeedback(Vector2D position, double damage, double radius, int ignoreId, SpellId? spellId)
    {
        RegisterSplashPulse(position, radius);
        combatSpatialIndex.CollectWithinRadius(position, radius, ignoreId, spatialQueryBuffer);
        foreach (var target in spatialQueryBuffer)
            DamageTargetWithFeedback(target, damage * ShieldMultiplier(target, position, damage), spellId: spellId);
        arenaEnvironment?.DamagePropsInRadius(position, arenaWidth, arenaHeight, radius, damage);
    }

    private void Shatter(Vector2D position, double damage, int ignoreId)
    {
        FrostShatters++;
        RegisterFrostNovaFeedback(position, FrostShatter.Radius);
        Splash(position, damage, FrostShatter.Radius, ignoreId);
    }

    private void ChainFrom(Vector2D position, ProjectileState source, ICollection<ProjectileState> spawned)
    {
        var target = NearestTarget(position, minimumDistance: 12);
        if (target is null) return;
        var direction = Vector2D.DirectionTo(position, target.Position);
        var speed = source.Velocity.Length * 1.2;
        var effects = new ProjectileEffects(false, source.ChainsLeft - 1, source.SplashRadius, source.Status, 0, 0)
        {
            Combination = source.Combination,
            Rank = source.Rank,
            Surge = source.Surge,
            AdditionalStatuses = source.AdditionalStatuses,
        };
        spawned.Add(new ProjectileState(position, direction * speed, Math.Max(4, source.Radius - 1), source.Damage * 0.82, source.Spell, effects));
    }

    private static bool IsOnScreen(Vector2D position, double width, double height, double margin) => position.X >= -margin && position.Y >= -margin && position.X <= width + margin && position.Y <= height + margin;

    private sealed class LightningTrace(Vector2D from, Vector2D to, double life)
    {
        public Vector2D From { get; } = from;
        public Vector2D To { get; } = to;
        public double Life { get; set; } = life;
    }
}
