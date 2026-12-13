using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using RudhraLekha.UI.Components;

namespace RudhraLekha.UI.Tests;

public sealed class BrowserLifetimeTests : ComponentTestContext
{
    private readonly Browser _browser = new();

    public BrowserLifetimeTests()
    {
        Services.AddRudhraLekhaUI();
        Services.AddSingleton<IJSRuntime>(_browser);
    }

    [Theory]
    [InlineData("detach")]
    [InlineData("release")]
    [InlineData("disconnect")]
    public async Task Leaving_a_form_during_navigation_releases_its_keyboard_handler_once(string interruption)
    {
        _browser.Interrupt = interruption;
        var form = Render<EnterNavForm>();
        Assert.Equal(["import", "attach"], _browser.Calls);
        await form.Instance.DisposeAsync();
        await form.Instance.DisposeAsync();
        Assert.Equal(["import", "attach", "detach", "release"], _browser.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_module_loaded_after_leaving_the_screen_is_released_without_starting(bool clock)
    {
        _browser.Delay = "import";
        IAsyncDisposable component = clock
            ? Render<WelcomeClockBanner>().Instance
            : Render<EnterNavForm>().Instance;
        Assert.Equal(["import"], _browser.Calls);
        await component.DisposeAsync();
        _browser.Resume.SetResult();
        await _browser.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(["import", "release"], _browser.Calls);
    }

    [Fact]
    public async Task A_clock_started_after_leaving_the_dashboard_is_stopped_and_released()
    {
        _browser.Delay = "start";
        var clock = Render<WelcomeClockBanner>();
        Assert.Equal(["import", "start"], _browser.Calls);
        await clock.Instance.DisposeAsync();
        _browser.Resume.SetResult();
        await _browser.TimerReleased.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Contains("dispose", _browser.Calls);
        Assert.Equal(2, _browser.Calls.Count(call => call == "release"));
    }

    [Fact]
    public async Task Canceling_the_timer_cleanup_does_not_skip_releasing_the_clock_module()
    {
        _browser.Interrupt = "dispose";
        var clock = Render<WelcomeClockBanner>();
        await clock.Instance.DisposeAsync();
        Assert.Equal(["import", "start", "dispose", "release", "release"], _browser.Calls);
    }

    private sealed class Browser : IJSRuntime, IJSObjectReference
    {
        public string? Delay { get; set; }
        public string? Interrupt { get; set; }
        public List<string> Calls { get; } = [];
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource TimerReleased { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

#pragma warning disable BL0016 // This test double intentionally propagates simulated interop failures.
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) =>
            InvokeAsync<T>(identifier, default, args);
#pragma warning restore BL0016

        public async ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Calls.Add(identifier);
            if (identifier == Delay) await Resume.Task.WaitAsync(cancellationToken);
            if (identifier == "detach" && Interrupt == "disconnect") throw new JSDisconnectedException("Page gone");
            if (identifier == Interrupt) throw new TaskCanceledException();
            if (identifier is "attach" or "start") Finished.TrySetResult();
            return identifier is "import" or "start" ? (T)(object)this : default!;
        }

        public ValueTask DisposeAsync()
        {
            Calls.Add("release");
            Finished.TrySetResult();
            if (Calls.Count(call => call == "release") == 2) TimerReleased.TrySetResult();
            if (Interrupt == "release") throw new TaskCanceledException();
            return ValueTask.CompletedTask;
        }
    }
}
