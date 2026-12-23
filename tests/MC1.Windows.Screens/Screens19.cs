using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using MC1.Core.Mcoimg;
using MC1.Core.Services;
using MC1.Core.Simulation;
using MC1.Core.Utilities;
using MC1.Windows.Controls;
using MC1.Windows.Services;
using MC1.Windows.ViewModels;
using MC1.Windows.Views;

/// <summary>Takes the samples as fast as they would be heard.</summary>
sealed class SilentOutput : IAudioOutput
{
    public IPlayingSound Play(int sampleRate, int channels, Func<float[], int> render, int bufferMs) => new Sound(sampleRate * bufferMs / 1000, bufferMs, channels, render);

    private sealed class Sound : IPlayingSound
    {
        private readonly long _start = Environment.TickCount64;
        private volatile bool _stop;
        public Sound(int frames, int ms, int channels, Func<float[], int> render) => Task.Run(async () =>
        {
            var buffer = new float[frames * channels];
            while (!_stop && render(buffer) > 0) await Task.Delay(ms);
            IsFinished = true;
        });
        public double Position => (Environment.TickCount64 - _start) / 1000.0;
        public bool IsFinished { get; private set; }
        public void Dispose() => _stop = true;
    }
}

/// <summary>Screens of what came with MeshCore One 1.8.0 and 1.9.0.</summary>
sealed class Screens19(MeshApp core, MainWindowViewModel vm, MainWindow win, SimulatedRadio sim, Action<string> shot, Action<int> pump, string outDir, string theme, string[]? only)
{
    private bool Wants(string name) => only is null || only.Any(o => name.StartsWith(o) || o.StartsWith(name));

    /// <summary>A view-model's dialog in a window of its own.</summary>
    private void Dialog(string name, object model, double width, double height, Action<Window>? prepare = null)
    {
        if (!Wants(name)) return;
        var w = new Window { Width = width, Height = height, Content = new ContentControl { Content = model } };
        w.Show();
        pump(500);
        prepare?.Invoke(w);
        pump(400);
        w.CaptureRenderedFrame()?.Save(Path.Combine(outDir, $"{name}-{theme.ToLowerInvariant()}.png"));
        Console.WriteLine("saved " + name);
        w.Close();
    }

    private static McoRaster Heart()
    {
        string[] rows = ["................", "................", "...rrr...rrr....", "..rrrrr.rrrrr...", ".rrwwrrrrrrrrr..", ".rrwrrrrrrrrrr..", ".rrrrrrrrrrrrr..", ".rrrrrrrrrrrrr..", "..rrrrrrrrrrr...", "...rrrrrrrrr....", "....rrrrrrr.....", ".....rrrrr......", "......rrr.......", ".......r........", "................", "................"];
        return new McoRaster(16, 16, 2, string.Concat(rows).Select(c => c == 'r' ? 3 : c == 'w' ? 0 : 0).ToArray());
    }

    public void Chats()
    {
        vm.Navigate(Page.Chats);
        const string tune = "sq1:#fKAyc7W0pXd1Em&+\"uJPY\"";
        sim.ReceiveChannelMessageForTest(0, "Ada", McoCodec.EncodeDrawing(Heart(), false));
        sim.ReceiveChannelMessageForTest(0, "Ben", "Listen to this " + tune);
        sim.ReceiveChannelMessageForTest(0, "Ada", "Meet at the north trailhead at 9, bring the spare antenna");
        pump(900);
        vm.Chats.Reload();
        vm.Chats.OpenByKeyForce("ch:0");
        pump(700);
        vm.Toasts.Clear();
        pump(300);
        shot("90-chat-picture-tune");
        var chat = vm.Chats.Active!;

        // Tunes play one at a time, and the player shown is the one that sounds.
        Audio.Output = new SilentOutput();
        var tunes = chat.Messages.SelectMany(m => m.Tunes).ToList();
        var other = new TuneItemViewModel("other", MC1.Core.Meshseq.SeqCodec.DecodeSong(tune), MC1.Core.Meshseq.SeqCodec.Find(tune)[0].Summary());
        other.ToggleCommand.Execute(null);
        pump(500);
        tunes[0].ToggleCommand.Execute(null);
        pump(900);
        Console.WriteLine($"tunes: other playing={other.IsPlaying} this playing={tunes[0].IsPlaying} at {tunes[0].Progress:0.00}");
        shot("90e-tune-playing");
        tunes[0].Seek(0.9);
        pump(300);
        var late = tunes[0].Progress;
        pump(2500);
        Console.WriteLine($"tunes: after a jump {late:0.00}, then playing={tunes[0].IsPlaying}");
        Audio.Output = null;
        tunes[0].ToggleCommand.Execute(null);
        pump(300);
        Console.WriteLine($"tunes: without sound output playing={tunes[0].IsPlaying} [{tunes[0].Problem}]");

        if (Wants("90b-chat-actions"))
        {
            var m = chat.Messages.Last(x => !x.IsOutgoing);
            Dialog("90b-chat-actions", new MessageActionsViewModel(m), 380, 440);
            foreach (var q in new MessageActionsViewModel(m).QuickReplies) Console.WriteLine("quick reply: " + q);
        }
        chat.Draft = McoCodec.EncodeDrawing(Heart(), true);
        Console.WriteLine($"rich: {chat.IsRich} {chat.RichTitle} {chat.RichBudget} [{chat.RichProblem}]");
        shot("90c-composer-picture");
        chat.Draft = tune;
        shot("90d-composer-tune");
        chat.Draft = "";
        chat.OpenSearch();
        chat.SearchText = "antenna";
        pump(700);
        Console.WriteLine($"search in chat: {chat.SearchStatus}");
        chat.ToggleSearchResultsCommand.Execute(null);
        shot("91-chat-search");
        chat.CloseSearch();
        vm.Chats.Search = "the";
        pump(900);
        Console.WriteLine($"global search rows: {vm.Chats.ListRows.Count}");
        shot("91b-search-all");
        if (vm.Chats.ListRows.OfType<MessageHitItem>().FirstOrDefault() is { } hit)
        {
            vm.Chats.SelectedRow = hit;
            pump(700);
            Console.WriteLine($"hit opened: {vm.Chats.Active?.Key} {vm.Chats.Active?.SearchStatus} selected={vm.Chats.SelectedRow is MessageHitItem}");
            shot("91c-search-hit");
        }
        vm.Chats.Search = "";
        vm.Chats.Active?.CloseSearch();
        pump(300);

        var draft = new PixelDraft();
        foreach (var (x, y) in new[] { (3, 3), (12, 3), (12, 12), (3, 12), (3, 3) }) draft.Touch(x, y);
        draft.EndStroke();
        draft.Tool = PixelTool.Fill;
        draft.Color = 6;
        draft.Touch(8, 8);
        draft.EndStroke();
        Dialog("92-pixel-paint", new PixelPaintViewModel(chat, draft), 460, 690);
        Dialog("93-quick-replies", new QuickRepliesViewModel(), 620, 760);
        Dialog("93b-quick-reply-editor", new QuickReplyEditorViewModel(new QuickReply { Text = "{sender} heard you via {lastHopName}, {snr}" }), 480, 470);
        Figures();
    }

    /// <summary>Busy bars animate only while they can be seen: a hidden one would redraw the window all the time (issue #1).</summary>
    public void BusyBars()
    {
        var bar = new BusyBar { IsIndeterminate = true, Width = 60 };
        var page = new Border { Child = bar };
        var w = new Window { Width = 200, Height = 100, Content = page };
        bool Runs() { pump(50); return bar.Classes.Contains(":indeterminate"); }
        w.Show();
        var shown = Runs();
        bar.IsVisible = false; var hidden = Runs();
        bar.IsVisible = true; page.IsVisible = false; var pageHidden = Runs();
        page.IsVisible = true; var again = Runs();
        w.Close(); var closed = Runs();
        Console.WriteLine((shown, hidden, pageHidden, again, closed) == (true, false, false, true, false) ? "busy bars: ok" : $"FAILED busy bars: shown={shown} hidden={hidden} page hidden={pageHidden} again={again} closed={closed}");
        foreach (var b in win.GetVisualDescendants().OfType<ProgressBar>().Where(b => b.Classes.Contains(":indeterminate") && !b.IsEffectivelyVisible))
            Console.WriteLine($"FAILED hidden busy bar still animates in {b.GetVisualAncestors().OfType<UserControl>().FirstOrDefault()?.GetType().Name}");
    }

    public void Rest()
    {
        // Watchlist, contact details, sharing.
        var contacts = core.Contacts.GetAll();
        foreach (var c in contacts.Where(c => core.Watchlist.CanWatch(c)).Take(3)) Wait(core.Watchlist.SetWatchedAsync(c, true));
        Wait(core.Watchlist.RefreshAsync());
        vm.Navigate(Page.Contacts);
        vm.Contacts.Reload();
        pump(400);
        foreach (var w in vm.Contacts.Watchlist) Console.WriteLine($"watch: {w.Name} [{w.Battery}] {w.Detail} failed={w.HasFailed}");
        var friend = contacts.First(c => c.ContactType == MeshCore.ContactType.Chat);
        vm.Contacts.Select(friend.Id);
        pump(400);
        shot("95-watchlist");
        if (win.GetVisualDescendants().OfType<ContactDetailView>().FirstOrDefault()?.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is { } details) { details.ScrollToEnd(); shot("95b-contact-sharing"); }
        var sharing = new TelemetrySharingViewModel();
        Dialog("95c-sharing-permissions", sharing, 640, 700);

        // Packet log.
        vm.Navigate(Page.Tools);
        vm.Tools.Selected = vm.Tools.Items.First(i => i.Id == "rxlog");
        pump(600);
        vm.Tools.RxLog.GroupDuplicates = true;
        pump(300);
        vm.Tools.RxLog.Selected = vm.Tools.RxLog.Rows.FirstOrDefault(r => r.HasCopies) ?? vm.Tools.RxLog.Rows.FirstOrDefault();
        shot("96-rx-log");
        vm.Tools.RxLog.Search = "zzzz";
        pump(400);
        shot("96b-rx-log-empty");
        vm.Tools.RxLog.ClearFiltersCommand.Execute(null);
        vm.Tools.RxLog.GroupDuplicates = false;

        // Live Map.
        vm.Tools.Selected = vm.Tools.Items.First(i => i.Id == "livemap");
        pump(1500);
        var live = vm.Tools.LiveMap;
        Console.WriteLine($"live map: {live.Status} feed={live.Feed.Count} markers={live.Markers.Count} busy={live.Animations.IsBusy} trails={live.Animations.HasTrails}");
        shot("97-live-map");
        live.Selected = live.Feed.FirstOrDefault(f => f.Type != "ACK" && f.Detail.Contains("via")) ?? live.Feed.FirstOrDefault();
        pump(500);
        shot("97b-live-map-packet");
        live.CloseDetailsCommand.Execute(null);
        live.StartReplayCommand.Execute(null);
        live.Speed = 3;
        pump(2500);
        Console.WriteLine($"replay: {live.Status} at {live.PlayheadText} playing={live.IsPlaying} busy={live.Animations.IsBusy}");
        vm.Toasts.Clear();
        pump(100);
        shot("97c-live-map-replay");
        live.ReturnToLiveCommand.Execute(null);
        // Half a small screen.
        if (Wants("97d-live-map-narrow"))
        {
            (win.Width, win.Height) = (700, 760);
            pump(500);
            shot("97d-live-map-narrow");
            vm.Tools.Selected = vm.Tools.Items.First(i => i.Id == "rxlog");
            pump(500);
            shot("96c-rx-log-narrow");
            vm.Navigate(Page.Contacts);
            shot("95d-watchlist-narrow");
            (win.Width, win.Height) = (1280, 820);
            pump(400);
        }

        // Map grid.
        vm.Navigate(Page.Map);
        vm.Map.ShowGrid = true;
        pump(800);
        vm.Map.FitAllCommand.Execute(null);
        shot("98-map-grid");
        vm.Map.ShowGrid = false;

        // Spruce.
        vm.Navigate(Page.Settings);
        vm.Settings.ShowCategory("general");
        vm.Settings.PickColorThemeCommand.Execute(vm.Settings.ColorThemes[1]);
        shot("99-spruce-settings");
        vm.Navigate(Page.Chats);
        vm.Chats.OpenByKeyForce("ch:0");
        core.Messages.QueueChannelMessage(0, "Snow in the woods tonight");
        pump(700);
        shot("99b-spruce-chat");
        vm.Settings.PickColorThemeCommand.Execute(vm.Settings.ColorThemes[0]);
        vm.Navigate(Page.Settings);
        vm.Settings.ShowCategory("notifications");
        shot("99c-battery-level");
    }

    private void Wait(Task t)
    {
        for (var i = 0; i < 2000 && !t.IsCompleted; i++) pump(20);
        if (t.IsFaulted) Console.WriteLine("failed: " + t.Exception!.GetBaseException().Message);
    }

    /// <summary>Every kind of shape a picture can hold.</summary>
    private void Figures()
    {
        if (!Wants("94-picture-shapes")) return;
        var red = new McoStyle(null, 3, 2);
        var doc = new McoDocument(64, 48, 2, 0,
        [
            new McoFigure.Rectangle(new(4, 4), new(24, 16), new(24, 4), new McoStyle(4, 2, 1)),
            new McoFigure.Ellipse(new(32, 10), new(56, 16), new(44, 18), new McoStyle(5, 2, 1)),
            new McoFigure.Line(new(4, 22), new(28, 30), red),
            new McoFigure.Wave(new(32, 26), new(58, 26), 5, false, new McoStyle(null, 6, 2)),
            new McoFigure.Path([new(6, 34), new(16, 44), new(26, 34)], true, new McoStyle(7, 2, 1)),
            new McoFigure.Dot(new(32, 38), new McoStyle(null, 3, 6)),
            new McoFigure.Text(new(38, 32), 24, 1, 8, "Hi mesh", new McoStyle(null, 2, 1)),
        ], null, null);
        var w = new Window { Width = 420, Height = 330, Content = new PictureView { Picture = new McoImageContent.Document(doc), LongestSide = 384 } };
        w.Show();
        pump(300);
        w.CaptureRenderedFrame()?.Save(Path.Combine(outDir, $"94-picture-shapes-{theme.ToLowerInvariant()}.png"));
        w.Close();
    }
}
