using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Exo;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Settings;

namespace KagerowBlur
{
    /// <summary>
    /// ベクターブラーのタイプ（AE CC Vector Blur 互換）
    /// </summary>
    public enum VectorBlurType
    {
        [Display(Name = "ナチュラル")]
        Natural,

        [Display(Name = "一定の長さ")]
        ConstantLength,

        [Display(Name = "垂直")]
        Perpendicular,

        [Display(Name = "中心方向")]
        DirectionCenter,

        [Display(Name = "フェーディング")]
        DirectionFading
    }

    /// <summary>
    /// マップソースの種類
    /// </summary>
    public enum MapSourceType
    {
        [Display(Name = "現在の映像")]
        CurrentFrame,

        [Display(Name = "外部ファイル")]
        ExternalFile
    }

    [VideoEffect("陽炎ブラー", ["加工"], ["Kagerow", "blur"])]
    internal class KagerowBlurEffect : VideoEffectBase
    {
        public override string Label => "陽炎ブラー";

        // --- 基本設定 ---

        [Display(GroupName = "基本", Name = "タイプ", Description = "ブラーの種類を選択します。")]
        [EnumComboBox]
        public VectorBlurType Type { get => _type; set => Set(ref _type, value); }
        private VectorBlurType _type = VectorBlurType.Natural;

        [Display(GroupName = "基本", Name = "ぼかし量", Description = "ブラーの強度（長さ）を設定します。")]
        [AnimationSlider("F1", "", -100, 100)]
        public Animation Amount { get; } = new Animation(20, -500, 500);

        [Display(GroupName = "基本", Name = "品質", Description = "重ね合わせる枚数。値を上げると滑らかになりますが重くなります。")]
        [AnimationSlider("F0", "回", 1, 64)]
        public Animation Samples { get; } = new Animation(16, 1, 64);

        // --- マップソース設定 ---

        [Display(GroupName = "マップ", Name = "マップ元", Description = "ベクトルを算出する画像を選びます。")]
        [EnumComboBox]
        public MapSourceType MapSource { get => _mapSource; set => Set(ref _mapSource, value); }
        private MapSourceType _mapSource = MapSourceType.CurrentFrame;

        [Display(GroupName = "マップ", Name = "外部ファイル", Description = "マップ元が「外部ファイル」の時に使用される画像や動画を選択します。\n動画を指定した場合はタイムラインに合わせて自動再生されます。")]
        [FileSelector(FileGroupType.VideoItem)]
        public string MapFilePath { get => _mapFilePath; set => Set(ref _mapFilePath, value); }
        private string _mapFilePath = string.Empty;

        [Display(GroupName = "マップ", Name = "平滑化", Description = "ベクトル検出前の画像の滑らかさ。ノイズが多い場合や、ブラーの軌跡を滑らかにしたい場合は上げてください。")]
        [AnimationSlider("F1", "", 0, 50)]
        public Animation Smoothness { get; } = new Animation(5.0, 0, 50);

        [Display(GroupName = "マップ", Name = "角度", Description = "ベクトルの方向を回転させます。\n0°でエッジと直角、90°でエッジに沿う方向に伸びます。")]
        [AnimationSlider("F1", "°", -180, 180)]
        public Animation AngleOffset { get; } = new Animation(0, -180, 180);

        public override IEnumerable<string> CreateExoVideoFilters(int keyFrameIndex, ExoOutputDescription exoOutputDescription)
        {
            return [];
        }

        public override IVideoEffectProcessor CreateVideoEffect(IGraphicsDevicesAndContext devices)
        {
            return new KagerowBlurEffectProcessor(devices, this);
        }

        protected override IEnumerable<IAnimatable> GetAnimatables() => [Amount, Samples, Smoothness, AngleOffset];
    }
}