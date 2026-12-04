using System.Collections.Generic;
using Newtonsoft.Json;
using Oxide.Game.Rust.Cui;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("SelfTattoo", "Nervesta", "0.2.0")]
    [Description("タトゥーチェアに1人で座ってRキーを押すと、自分で自分にタトゥーを入れられる")]
    public class SelfTattoo : RustPlugin
    {
        private const string PermUse = "selftattoo.use";
        private const string UiName = "SelfTattoo.Button";
        private const string UiCommand = "selftattoo.start";

        // 今案内を表示しているプレイヤー
        private readonly HashSet<ulong> _shown = new HashSet<ulong>();
        // タトゥーチェアに座っているプレイヤー
        private readonly HashSet<BasePlayer> _seated = new HashSet<BasePlayer>();

        private Timer _refreshTimer;

        #region Config

        private Configuration _config;

        private class Configuration
        {
            [JsonProperty("チャットコマンド名")]
            public string ChatCommand = "selftattoo";

            [JsonProperty("案内表示の更新間隔（秒）")]
            public float RefreshInterval = 0.5f;

            [JsonProperty("読み込み時に権限を自動で付けるグループ（存在するものだけ）")]
            public List<string> AutoGrantGroups = new List<string> { "default", "admin", "owner", "moderator" };
        }

        protected override void LoadDefaultConfig() => _config = new Configuration();

        protected override void LoadConfig()
        {
            base.LoadConfig();
            try
            {
                _config = Config.ReadObject<Configuration>();
                if (_config == null) throw new System.Exception();
            }
            catch
            {
                PrintWarning("設定ファイルが読めなかったので初期値を使います");
                LoadDefaultConfig();
            }
            SaveConfig();
        }

        protected override void SaveConfig() => Config.WriteObject(_config);

        #endregion

        #region Lang

        protected override void LoadDefaultMessages()
        {
            lang.RegisterMessages(new Dictionary<string, string>
            {
                ["Hint"] = "[R] セルフタトゥー",
                ["NoPermission"] = "セルフタトゥーを使う権限がありません。",
                ["NotInChair"] = "タトゥーチェアに座ってから使ってください。",
                ["ArtistPresent"] = "スツールに彫り師がいるので、2人用のタトゥーで進めてください。",
                ["AlreadyInSession"] = "すでにタトゥーのセッション中です。",
                ["CannotNow"] = "今はセルフタトゥーを始められません。"
            }, this, "ja");

            lang.RegisterMessages(new Dictionary<string, string>
            {
                ["Hint"] = "[R] Self Tattoo",
                ["NoPermission"] = "You don't have permission to use self tattoo.",
                ["NotInChair"] = "Sit in a tattoo chair first.",
                ["ArtistPresent"] = "Someone is on the stool. Use the normal two-player tattoo.",
                ["AlreadyInSession"] = "You are already in a tattoo session.",
                ["CannotNow"] = "You can't start a self tattoo right now."
            }, this);
        }

        private string Msg(string key, BasePlayer player) => lang.GetMessage(key, this, player?.UserIDString);

        #endregion

        #region Oxide hooks

        private void Init()
        {
            permission.RegisterPermission(PermUse, this);
            cmd.AddChatCommand(_config.ChatCommand, this, nameof(CmdSelfTattoo));
        }

        private void OnServerInitialized()
        {
            // リロード時、すでに座っている人を拾う
            foreach (var player in BasePlayer.activePlayerList)
            {
                if (player.GetMounted() is TattooChair) _seated.Add(player);
            }
            foreach (var group in _config.AutoGrantGroups)
            {
                if (permission.GroupExists(group) && !permission.GroupHasPermission(group, PermUse))
                {
                    permission.GrantGroupPermission(group, PermUse, this);
                    Puts($"グループ {group} に {PermUse} を付けました");
                }
            }
            _refreshTimer = timer.Every(_config.RefreshInterval, RefreshAll);
        }

        private void Unload()
        {
            _refreshTimer?.Destroy();
            foreach (var player in BasePlayer.activePlayerList) HideButton(player);
        }

        private void OnEntityMounted(BaseMountable entity, BasePlayer player)
        {
            if (entity is TattooChair && player != null) _seated.Add(player);
        }

        private void OnEntityDismounted(BaseMountable entity, BasePlayer player)
        {
            if (!(entity is TattooChair) || player == null) return;
            _seated.Remove(player);
            HideButton(player);
        }

        // 1人で座っている間、Rキー（リロード）で開始
        private void OnPlayerInput(BasePlayer player, InputState input)
        {
            if (player == null || input == null || !_seated.Contains(player)) return;
            if (!input.WasJustPressed(BUTTON.RELOAD)) return;
            if (!_shown.Contains(player.userID)) return; // 案内が出ている＝始められる状態のときだけ
            TryStart(player);
        }

        private void OnPlayerDisconnected(BasePlayer player)
        {
            _seated.Remove(player);
            _shown.Remove(player.userID);
        }

        #endregion

        #region Logic

        // 座っている人ごとに、ボタンを出すべきかを見直す
        private void RefreshAll()
        {
            _seated.RemoveWhere(p =>
            {
                if (p != null && p.IsConnected && p.GetMounted() is TattooChair) return false;
                HideButton(p);
                return true;
            });

            foreach (var player in _seated)
            {
                if (CanShowButton(player)) ShowButton(player);
                else HideButton(player);
            }
        }

        private bool CanShowButton(BasePlayer player) => GetStartError(player) == null;

        // 始められないときは理由のキーを返す。始められるなら null
        private string GetStartError(BasePlayer player)
        {
            if (!permission.UserHasPermission(player.UserIDString, PermUse)) return "NoPermission";
            var chair = player.GetMounted() as TattooChair;
            if (chair == null) return "NotInChair";
            if (chair.Stool != null && chair.Stool.AnyMounted()) return "ArtistPresent";
            if (player.HasTattooArtist()) return "AlreadyInSession";
            if (player.IsDead() || player.IsWounded()) return "CannotNow";
            return null;
        }

        private void TryStart(BasePlayer player)
        {
            if (player == null) return;

            var error = GetStartError(player);
            if (error != null)
            {
                SendReply(player, Msg(error, player));
                return;
            }

            HideButton(player);

            // ゲーム標準の tattoo.edit と同じ：客＝自分、彫り師＝自分
            if (!player.StartTattooSession(player))
            {
                SendReply(player, Msg("AlreadyInSession", player));
                return;
            }

            (player.GetMounted() as TattooChair)?.UpdateTattooSessionFlag();
        }

        #endregion

        #region Commands

        private void CmdSelfTattoo(BasePlayer player, string command, string[] args) => TryStart(player);

        [ConsoleCommand(UiCommand)]
        private void CcmdStart(ConsoleSystem.Arg arg) => TryStart(arg.Player());

        #endregion

        #region UI

        // カーソルは出さない（視点移動を邪魔しない）。案内だけ表示して、Rキーで始める
        private void ShowButton(BasePlayer player)
        {
            if (_shown.Contains(player.userID)) return;
            _shown.Add(player.userID);

            var container = new CuiElementContainer();
            var panel = container.Add(new CuiPanel
            {
                Image = { Color = "0.1 0.1 0.1 0.75" },
                RectTransform = { AnchorMin = "0.43 0.20", AnchorMax = "0.57 0.24" }
            }, "Hud", UiName);

            container.Add(new CuiLabel
            {
                RectTransform = { AnchorMin = "0 0", AnchorMax = "1 1" },
                Text = { Text = Msg("Hint", player), FontSize = 15, Align = TextAnchor.MiddleCenter, Color = "1 1 1 1" }
            }, panel);

            CuiHelper.AddUi(player, container);
        }

        private void HideButton(BasePlayer player)
        {
            if (player == null) return;
            if (!_shown.Remove(player.userID)) return;
            CuiHelper.DestroyUi(player, UiName);
        }

        #endregion
    }
}
