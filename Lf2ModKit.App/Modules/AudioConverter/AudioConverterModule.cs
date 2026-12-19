using System.Windows.Controls;
using Lf2ModKit.App.Abstractions;

namespace Lf2ModKit.App.Modules.AudioConverter;

public sealed class AudioConverterModule : IToolModule
{
    public string Id => "audio-converter";
    public string Title => "音效轉檔 (WAV→MP3)";
    public string Description => "體檢 .wav 音效（採樣率／峰值／開頭靜音）、即時 A/B 試聽並批次轉為固定規格 .mp3";

    public UserControl CreateView() => new AudioConverterView();
}