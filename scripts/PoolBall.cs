#nullable enable

using Godot;

public partial class PoolBall : RigidBody2D
{
    private static PoolBall? activeBall;
    private bool dragging = false;
    private Vector2 dragStart;
    private Line2D? aimLine;
    private const float MovingThreshold = 5.0f;

    // --- GÃ¶rselleÅŸtirme ve Stat DeÄŸiÅŸkenleri ---
    private bool _isMyBall = false;
    private bool _isTextureLoaded = false; // GÃ¶rsel yÃ¼klendi mi kontrolÃ¼

    // Yeni: Ã–nceki canÄ± tutmak iÃ§in (popup hasar hesaplamasÄ± iÃ§in)
    private int _previousHealth = -1;
    
    // Shield tracking
    private int _currentShield = 0;
    private Label? _shieldLabel;

    public IBallAbility? BallAbility { get; private set; }
    private bool _hasTriggeredStopAbility = false;
    private bool _stopAbilityArmed = false;
    private bool _stopAbilityHasMoved = false;
    private double _stopAbilityStopDuration = 0.0;
    private double _dbgTimer = 0.0; // [STOPDBG] logu iÃ§in (test bitince silinebilir)
    private bool _hasUsedInvulnerable = false;
    private Label? _abilityLabel;

    public int TeamId = -1;
    private float _drawRadius = 25.3f;

    public override void _Ready()
    {
        aimLine = GetNodeOrNull<Line2D>("AimLine");
        _abilityLabel = GetNodeOrNull<Label>("HealthUI/AbilityLabel");
        _shieldLabel = GetNodeOrNull<Label>("HealthUI/ShieldLabel");
        GD.Print($"[BALL-CLIENT] Top hazÄ±r: {Name} | Global Pozisyon: {GlobalPosition} | TakÄ±m: {TeamId} | ShieldLabel Bulundu: {_shieldLabel != null}");
        if (aimLine != null) aimLine.Visible = false;

        InputPickable = true;
        AddToGroup("balls"); // ToplarÄ±n senkronizasyonu iÃ§in gruba ekliyoruz
    }

    // YENÄ°: Sunucudan gelen gÃ¶rsel indeksini uygular
    [Rpc(MultiplayerApi.RpcMode.AnyPeer)]
    public void SetBallTexture(int templateId)
    {
        GD.Print($"[BALL-TEXTURE] {Name} iÃ§in animasyon atanÄ±yor: {templateId}");

        var animSprite = GetNodeOrNull<AnimatedSprite2D>("animatedBall");
        if (animSprite != null)
        {
            string animName = templateId.ToString(); // Animasyon isimleri sayÄ± ÅŸeklinde
            if (animSprite.SpriteFrames.HasAnimation(animName))
            {
                animSprite.Play(animName);
                _isTextureLoaded = true;
                QueueRedraw();
            }
            else
            {
                GD.PrintErr($"[BALL-TEXTURE] Animasyon bulunamadÄ±: {animName}");
            }
        }
    }


    public void SetAsMyBall(bool isMine)
    {
        _isMyBall = isMine;
        QueueRedraw();
    }

    public void SetAbility(string abilityJson)
    {
        BallAbility = AbilityFactory.CreateAbility(abilityJson);
        _hasTriggeredStopAbility = false;
        _stopAbilityArmed = false;
        _stopAbilityHasMoved = false;
        _stopAbilityStopDuration = 0.0;
        _hasUsedInvulnerable = false;
        if (BallAbility != null)
        {
            GD.Print($"[ABILITY] {Name} loaded ability: {BallAbility.GetType().Name}");
            // Yeteneklerin aÃ§Ä±klamasÄ±nÄ± label'da gÃ¶ster
            if (_abilityLabel != null)
            {
                _abilityLabel.Text = GetAbilityDescription(BallAbility);
            }
        }
    }

    public void UpdateStats(int health, int damage, int shield = 0)
    {
        var healthLabel = GetNodeOrNull<Label>("HealthUI/HealthLabel");
        var damageLabel = GetNodeOrNull<Label>("HealthUI/DamageLabel");

        if (healthLabel != null) healthLabel.Text = health.ToString();
        if (damageLabel != null) damageLabel.Text = damage.ToString();
        
        _currentShield = shield;
        
        // Shield UI Update - Try to find label if not cached
        if (_shieldLabel == null)
            _shieldLabel = GetNodeOrNull<Label>("HealthUI/ShieldLabel");
            
        if (_shieldLabel != null)
        {
            _shieldLabel.Text = shield > 0 ? shield.ToString() : "";
            _shieldLabel.Visible = shield > 0;
        }

        var healthBar = GetNodeOrNull<ProgressBar>("HealthUI/HealthBar");
        if (healthBar != null)
        {
            healthBar.MaxValue = 20;
            healthBar.Value = health;
        }

        // --- GÃœNCELLENEN KISIM: Hasar veya Ä°yileÅŸme KontrolÃ¼ ---
        // Sadece 'health < _previousHealth' yerine 'health != _previousHealth' kullanÄ±yoruz
        if (_previousHealth >= 0 && health != _previousHealth)
        {
            int diff = health - _previousHealth;
            string sign = diff > 0 ? "+" : ""; // Pozitifse baÅŸÄ±na + koyar
            ShowHitPopup($"{sign}{diff}");
        }

        // GÃ¼ncelle: bir sonraki karÅŸÄ±laÅŸtÄ±rma iÃ§in Ã¶nceki canÄ± sakla
        _previousHealth = health;
    }
    
    public void UpdateShield(int newShield)
    {
        _currentShield = newShield;
        
        // Try to find label if not cached
        if (_shieldLabel == null)
            _shieldLabel = GetNodeOrNull<Label>("HealthUI/ShieldLabel");
            
        if (_shieldLabel != null)
        {
            _shieldLabel.Text = newShield > 0 ? newShield.ToString() : "";
            _shieldLabel.Visible = newShield > 0;
            GD.Print($"[SHIELD-UPDATE] {Name} shield gÃ¼ncellendi: {newShield}");
        }
        else
        {
            GD.PrintErr($"[SHIELD-ERROR] {Name} iÃ§in ShieldLabel bulunamadÄ±!");
        }
    }

    // Yeni: Hasar/pop-up gÃ¶sterme metodu
    // Yeni: Hasar/pop-up gÃ¶sterme metodu
    private void ShowHitPopup(string text)
    {
        // Popup iÃ§in Label oluÅŸtur
        Label popup = new Label();
        popup.Text = text;
        popup.AddThemeFontSizeOverride("font_size", 30);

        // --- YENÄ° MANTIK: Pozitifse yeÅŸil, negatifse kÄ±rmÄ±zÄ± ---
        if (text.Contains("+"))
        {
            popup.AddThemeColorOverride("font_color", new Color(0.2f, 1, 0.2f)); // yeÅŸilimsi
        }
        else
        {
            popup.AddThemeColorOverride("font_color", new Color(1, 0.2f, 0.2f)); // kÄ±rmÄ±zÄ±msÄ±
        }

        // Godot 4 API: HorizontalAlignment ve VerticalAlignment kullan
        popup.HorizontalAlignment = HorizontalAlignment.Center;
        popup.VerticalAlignment = VerticalAlignment.Center;

        popup.Modulate = new Color(1, 1, 1, 1);
        popup.ZIndex = 1000;

        // BaÅŸlangÄ±Ã§ pozisyonu: topun Ã¼stÃ¼
        Vector2 startPos = new Vector2(0, -30);
        popup.Position = startPos;

        AddChild(popup);

        // Tween ile yukarÄ± hareket ve fade out
        var tween = CreateTween();
        tween.TweenProperty(popup, "position", startPos + new Vector2(0, -40), 0.9f).SetTrans(Tween.TransitionType.Sine).SetEase(Tween.EaseType.Out);
        tween.TweenProperty(popup, "modulate:a", 0.0f, 0.9f).SetTrans(Tween.TransitionType.Sine).SetEase(Tween.EaseType.Out);
        tween.TweenCallback(Callable.From(() => popup.QueueFree()));
    }

    public void UpdateShieldFromServer(int newShield)
    {
        UpdateShield(newShield);
    }
    
    public void ShowShieldPopup(int amount)
    {
        Label popup = new Label();
        popup.Text = $"-{amount} Shield";
        popup.AddThemeFontSizeOverride("font_size", 24);
        popup.AddThemeColorOverride("font_color", new Color(0.5f, 0.5f, 1.0f)); // mavi
        popup.HorizontalAlignment = HorizontalAlignment.Center;
        popup.VerticalAlignment = VerticalAlignment.Center;
        popup.Modulate = new Color(1, 1, 1, 1);
        popup.ZIndex = 1000;

        Vector2 startPos = new Vector2(0, -40);
        popup.Position = startPos;

        AddChild(popup);

        var tween = CreateTween();
        tween.TweenProperty(popup, "position", startPos + new Vector2(0, -30), 1.0f).SetTrans(Tween.TransitionType.Sine).SetEase(Tween.EaseType.Out);
        tween.TweenProperty(popup, "modulate:a", 0.0f, 1.0f).SetTrans(Tween.TransitionType.Sine).SetEase(Tween.EaseType.Out);
        tween.TweenCallback(Callable.From(() => popup.QueueFree()));
    }

    public void ShowInvulnerablePopup()
    {
        Label popup = new Label();
        popup.Text = "Invulnerable!";
        popup.AddThemeFontSizeOverride("font_size", 20);
        popup.AddThemeColorOverride("font_color", new Color(1.0f, 1.0f, 0.0f)); // sarÄ±
        popup.HorizontalAlignment = HorizontalAlignment.Center;
        popup.VerticalAlignment = VerticalAlignment.Center;
        popup.Modulate = new Color(1, 1, 1, 1);
        popup.ZIndex = 1000;

        Vector2 startPos = new Vector2(0, -50);
        popup.Position = startPos;

        AddChild(popup);

        var tween = CreateTween();
        tween.TweenProperty(popup, "position", startPos + new Vector2(0, -20), 1.2f).SetTrans(Tween.TransitionType.Sine).SetEase(Tween.EaseType.Out);
        tween.TweenProperty(popup, "modulate:a", 0.0f, 1.2f).SetTrans(Tween.TransitionType.Sine).SetEase(Tween.EaseType.Out);
        tween.TweenCallback(Callable.From(() => popup.QueueFree()));
    }

    // YENÄ°: Dice RÃ¼nÃ¼ Pop-up Efektleri
    public void ShowDiceLoss(int healthLoss)
    {
        Label popup = new Label();
        popup.Text = $"ÅANSSIZ! -{healthLoss} HP";
        popup.AddThemeFontSizeOverride("font_size", 26);
        popup.AddThemeColorOverride("font_color", new Color(1.0f, 0.2f, 0.2f)); // kÄ±rmÄ±zÄ±
        popup.HorizontalAlignment = HorizontalAlignment.Center;
        popup.VerticalAlignment = VerticalAlignment.Center;
        popup.Modulate = new Color(1, 1, 1, 1);
        popup.ZIndex = 1000;

        Vector2 startPos = new Vector2(0, -40);
        popup.Position = startPos;

        AddChild(popup);

        var tween = CreateTween();
        tween.TweenProperty(popup, "position", startPos + new Vector2(0, -50), 1.2f).SetTrans(Tween.TransitionType.Sine).SetEase(Tween.EaseType.Out);
        tween.TweenProperty(popup, "modulate:a", 0.0f, 1.2f).SetTrans(Tween.TransitionType.Sine).SetEase(Tween.EaseType.Out);
        tween.TweenCallback(Callable.From(() => popup.QueueFree()));
    }

    public void ShowDiceGain(int damageGain)
    {
        Label popup = new Label();
        popup.Text = $"ÅANSLI! +{damageGain} DMG";
        popup.AddThemeFontSizeOverride("font_size", 26);
        popup.AddThemeColorOverride("font_color", new Color(0.2f, 1.0f, 0.2f)); // yeÅŸil
        popup.HorizontalAlignment = HorizontalAlignment.Center;
        popup.VerticalAlignment = VerticalAlignment.Center;
        popup.Modulate = new Color(1, 1, 1, 1);
        popup.ZIndex = 1000;

        Vector2 startPos = new Vector2(0, -40);
        popup.Position = startPos;

        AddChild(popup);

        var tween = CreateTween();
        tween.TweenProperty(popup, "position", startPos + new Vector2(0, -50), 1.2f).SetTrans(Tween.TransitionType.Sine).SetEase(Tween.EaseType.Out);
        tween.TweenProperty(popup, "modulate:a", 0.0f, 1.2f).SetTrans(Tween.TransitionType.Sine).SetEase(Tween.EaseType.Out);
        tween.TweenCallback(Callable.From(() => popup.QueueFree()));
    }

    public void ShowDiceJackpot(int healAmount)
    {
        Label popup = new Label();
        popup.Text = $"ğŸ² JACKPOT! +{healAmount} HP";
        popup.AddThemeFontSizeOverride("font_size", 28);
        popup.AddThemeColorOverride("font_color", new Color(1.0f, 0.84f, 0.0f)); // altÄ±n sarÄ±
        popup.HorizontalAlignment = HorizontalAlignment.Center;
        popup.VerticalAlignment = VerticalAlignment.Center;
        popup.Modulate = new Color(1, 1, 1, 1);
        popup.ZIndex = 1000;

        Vector2 startPos = new Vector2(0, -40);
        popup.Position = startPos;

        AddChild(popup);

        var tween = CreateTween();
        tween.TweenProperty(popup, "position", startPos + new Vector2(0, -60), 1.5f).SetTrans(Tween.TransitionType.Bounce).SetEase(Tween.EaseType.Out);
        tween.TweenProperty(popup, "modulate:a", 0.0f, 1.5f).SetTrans(Tween.TransitionType.Sine).SetEase(Tween.EaseType.Out);
        tween.TweenCallback(Callable.From(() => popup.QueueFree()));
    }

    public override void _Draw()
    {
        // EÄŸer gÃ¶rsel yÃ¼klenemediyse yedek olarak bir daire Ã§iz (Hata tespiti iÃ§in)
        if (!_isTextureLoaded)
        {
            DrawCircle(Vector2.Zero, 14.0f, new Color(0.5f, 0.5f, 0.5f, 0.5f));
        }

        if (_isMyBall)
        {
            // Sadece benim olan topun etrafÄ±na halka Ã§iz
            DrawArc(Vector2.Zero, _drawRadius, 0, Mathf.Tau, 64, new Color(1, 0.84f, 0, 0.8f), 3.0f);
        }
    }

    private bool AnyBallMoving()
    {
        foreach (Node n in GetTree().GetNodesInGroup("balls"))
        {
            if (n is RigidBody2D rb && (rb.LinearVelocity.Length() > MovingThreshold || !rb.Sleeping))
                return true;
        }
        return false;
    }

    public override void _InputEvent(Viewport viewport, InputEvent @event, int shapeIdx)
    {
        if (Multiplayer.IsServer()) return;

        if (@event is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left && mb.Pressed)
        {
            // 1. Hareket kontrolÃ¼
            if (AnyBallMoving()) return;

            // 2. SÄ±ra kontrolÃ¼ (Client scriptinden sÄ±ranÄ±n bizde olup olmadÄ±ÄŸÄ±nÄ± al)
            var clientNode = GetTree().Root.FindChild("Client", true, false) as Node;
            if (clientNode != null) return;

            // 3. Sahiplik kontrolÃ¼ (Sadece kendi topuna niÅŸan alabilirsin)
            if (!_isMyBall) return;

            activeBall = this;
            dragging = true;
            dragStart = GetGlobalMousePosition();
            if (aimLine != null) aimLine.Visible = true;
        }
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (this != activeBall) return;

        if (@event is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left && !mb.Pressed && dragging)
        {
            dragging = false;
            if (aimLine != null) aimLine.Visible = false;

            Vector2 force = (dragStart - GetGlobalMousePosition()) * 5f;

            var serverNode = GetTree().Root.FindChild("Server", true, false) as Server;
            if (serverNode != null)
            {
                serverNode.RpcId(1, "RequestHitBall", Name, force);
            }

            activeBall = null;
        }
    }

    public override void _Process(double delta)
    {
        if (dragging && this == activeBall && aimLine != null)
        {
            aimLine.Points = new Vector2[] { Vector2.Zero, ToLocal(GetGlobalMousePosition()) };
        }
    }

    // on_stop yetenekleri yalnÄ±zca top gerÃ§ekten oyunda hareket ettikten sonra kurulabilir.
    // BÃ¶ylece spawn anÄ±nda Sleeping=true olmasÄ± yeteneÄŸi tetiklemez.
    public void ArmStopAbility()
    {
        if (BallAbility?.ActivateOnStop != true || _hasTriggeredStopAbility || _stopAbilityArmed)
            return;

        _stopAbilityArmed = true;
        _stopAbilityHasMoved = false;
        _stopAbilityStopDuration = 0.0;
        AbilityLogger.Log(this, BallAbility.GetType().Name, "ARMED", "Activation: stop; waiting for movement and stop");
    }

    public override void _PhysicsProcess(double delta)
    {
        if (!Multiplayer.IsServer() || BallAbility?.ActivateOnStop != true ||
            _hasTriggeredStopAbility || !_stopAbilityArmed)
            return;

        // [STOPDBG] Test bitince bu blok silinebilir.
        _dbgTimer += delta;
        if (_dbgTimer >= 1.0)
        {
            _dbgTimer = 0.0;
            GD.Print($"[STOPDBG] {Name} v={LinearVelocity.Length():F2} w={Mathf.Abs(AngularVelocity):F3} sleeping={Sleeping} moved={_stopAbilityHasMoved} still={_stopAbilityStopDuration:F2}");
        }

        // Ã–nce hareket gÃ¶rÃ¼lmeli; yeni oluÅŸturulmuÅŸ ve hiÃ§ oynatÄ±lmamÄ±ÅŸ toplar tetiklenmez.
        // EÅŸikler Server.AnyBallMoving() ile aynÄ± tutulur.
        // Uyuyan top (Sleeping) durmuÅŸ sayÄ±lÄ±r: Godot uyurken hÄ±zÄ± sÄ±fÄ±rlamayabilir (1-2 px/sn'de donabilir).
        bool hasMeaningfulMotion = !Sleeping &&
            (LinearVelocity.Length() > 1.0f || Mathf.Abs(AngularVelocity) > 0.05f);
        if (hasMeaningfulMotion)
        {
            _stopAbilityHasMoved = true;
            _stopAbilityStopDuration = 0.0;
            return;
        }

        if (!_stopAbilityHasMoved)
            return;

        // Sleeping bayraÄŸÄ±na gÃ¼venme: Sunucu dÃ¼ÅŸÃ¼k hÄ±zÄ± zaten durma kabul ediyor.
        // KÄ±sa bir sÃ¼re eÅŸik altÄ±nda kalmasÄ±, Ã§arpÄ±ÅŸma anÄ±ndaki geÃ§ici yavaÅŸlamayÄ± filtreler.
        _stopAbilityStopDuration += delta;
        if (_stopAbilityStopDuration < 0.35)
            return;

        AbilityLogger.Log(this, BallAbility.GetType().Name, "STOP_CONFIRMED",
            $"LinearSpeed: {LinearVelocity.Length():F2}; AngularSpeed: {Mathf.Abs(AngularVelocity):F3}; Sleeping: {Sleeping}");

        var clientNode = GetTree().Root.FindChild("Client", true, false) as Node;
        int templateId = HasMeta("texture_idx") ? (int)GetMeta("texture_idx") : 0;
        int vfxSeed = unchecked((int)GD.Randi());

        if (BallAbility is DefenseAbility def && def.Invulnerable && !_hasUsedInvulnerable)
        {
            AbilityLogger.Log(this, BallAbility.GetType().Name, "TRIGGERED", "Activation: stop, Invulnerable: true");
            BallAbility.Execute(this);
            AbilityLogger.Log(this, BallAbility.GetType().Name, "EXECUTE_RETURNED", "Activation: stop");
            _hasUsedInvulnerable = true;
            clientNode?.Rpc("SyncAbilityActivated", Name, "defense", def.Shield);
            clientNode?.Rpc("SyncInvulnerable", Name);
            clientNode?.Rpc("PlayAbilityVfx", Name, string.Empty, templateId, "defense_stop", GlobalPosition, 0f, vfxSeed);
        }
        else if (!(BallAbility is DefenseAbility def2 && def2.Invulnerable))
        {
            AbilityLogger.Log(this, BallAbility.GetType().Name, "TRIGGERED", "Activation: stop");
            BallAbility.Execute(this);
            AbilityLogger.Log(this, BallAbility.GetType().Name, "EXECUTE_RETURNED", "Activation: stop");
            if (BallAbility is DamageAbility dmg)
            {
                clientNode?.Rpc("SyncAbilityActivated", Name, "damage", dmg.Value);
                if (string.Equals(dmg.Effect, "meteor_shower", System.StringComparison.OrdinalIgnoreCase)
                    && dmg.AreaOfEffect > 0)
                {
                    int meteorSeed = unchecked((int)GD.Randi());
                    clientNode?.Rpc("PlayMeteorShower", GlobalPosition, (float)dmg.AreaOfEffect, meteorSeed);
                    GD.Print($"[METEOR] VFX broadcast on stop | Ball={Name} | AOE={dmg.AreaOfEffect} | Seed={meteorSeed}");
                }
                else
                {
                    clientNode?.Rpc("PlayAbilityVfx", Name, string.Empty, templateId, dmg.Effect, GlobalPosition, (float)dmg.AreaOfEffect, vfxSeed);
                }
            }
            else if (BallAbility is PhysicsAbility phy)
            {
                clientNode?.Rpc("SyncAbilityActivated", Name, "physics", (int)phy.Push);
                clientNode?.Rpc("PlayAbilityVfx", Name, string.Empty, templateId, "physics", GlobalPosition, Mathf.Max(phy.PullRadius, phy.AreaOfEffect), vfxSeed);
            }
        }

        _hasTriggeredStopAbility = true;
        _stopAbilityArmed = false;
    }

    public void ShowAbilityPopup(string abilityType, int value)
    {
        string text = abilityType switch
        {
            "damage" => $"+{value} Damage",
            "defense" => $"+{value} Defense",
            "physics" => $"{value} Physics",
            _ => "Ability!"
        };

        Label popup = new Label();
        popup.Text = text;
        popup.AddThemeFontSizeOverride("font_size", 22);
        popup.AddThemeColorOverride("font_color", new Color(1.0f, 0.8f, 0.0f)); // altÄ±n
        popup.HorizontalAlignment = HorizontalAlignment.Center;
        popup.VerticalAlignment = VerticalAlignment.Center;
        popup.Modulate = new Color(1, 1, 1, 1);
        popup.ZIndex = 1000;

        Vector2 startPos = new Vector2(0, -60);
        popup.Position = startPos;

        AddChild(popup);

        var tween = CreateTween();
        tween.TweenProperty(popup, "position", startPos + new Vector2(0, -20), 1.5f).SetTrans(Tween.TransitionType.Sine).SetEase(Tween.EaseType.Out);
        tween.TweenProperty(popup, "modulate:a", 0.0f, 1.5f).SetTrans(Tween.TransitionType.Sine).SetEase(Tween.EaseType.Out);
        tween.TweenCallback(Callable.From(() => popup.QueueFree()));
    }

    private void PlayDeathEffect()
    {
        GD.Print($"[CLIENT] {Name} iÃ§in patlama efekti oynatÄ±lÄ±yor.");
        var explosionScene = GD.Load<PackedScene>("res://scene/BallExplosion.tscn");
        if (explosionScene == null) return;

        var explosion = (GpuParticles2D)explosionScene.Instantiate();

        // Pozisyonu nesneyi eklemeden Ã–NCE yerel (Position) olarak veriyoruz
        // veya ekledikten hemen sonra GlobalPosition veriyoruz.
        explosion.Position = this.GlobalPosition;

        // Sahneye ekle
        GetParent().AddChild(explosion);

        // EÄŸer particles otomatik baÅŸlamazsa:
        explosion.Emitting = true;
    }

    private string GetAbilityDescription(IBallAbility ability)
    {
        if (ability is DamageAbility dmg)
        {
            string desc = $"+{dmg.Value} DMG";
            if (dmg.AreaOfEffect > 0) desc += $" AOE:{dmg.AreaOfEffect}";
            if (dmg.Duration > 0) desc += $" Dur:{dmg.Duration}";
            if (dmg.Pierce) desc += " Pierce";
            if (dmg.ActivateOnStop) desc += " (stop)";
            return desc;
        }
        else if (ability is DefenseAbility def)
        {
            if (def.Invulnerable) return def.ActivateOnStop ? "Invuln (stop)" : "Invuln";
            if (def.Reflect > 0f && def.Shield > 0) return $"+{def.Shield} Shd / {def.Reflect * 100:F0}% Refl";
            if (def.Reflect > 0f) return $"{def.Reflect * 100:F0}% Refl";
            if (def.Shield > 0) return $"+{def.Shield} Shd";
            return def.ActivateOnStop ? "Defense (stop)" : "Defense";
        }
        else if (ability is PhysicsAbility phy)
        {
            var parts = new System.Collections.Generic.List<string>();
            if (phy.Pull) parts.Add("Pull");
            if (phy.Push > 0) parts.Add($"+{(int)phy.Push} Push");
            if (phy.Bounce > 0) parts.Add($"+{phy.Bounce:F1} Bounce");
            if (phy.PushResist > 0) parts.Add($"+{(int)(phy.PushResist * 100)}% Res");
            if (phy.SoftImpact) parts.Add("Soft Impact");
            if (parts.Count > 0)
            {
                return string.Join(" ", parts);
            }
            return phy.ActivateOnStop ? "Physics (stop)" : "Physics";
        }
        return "Ability";
    }

}
