using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Autofac;
using FluentAssertions;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.Integration.Memory;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using NPC_Plugin_Chooser_2.Views;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Integration;

[Collection(NpcChooserIntegrationCollection.Name)]
public class PreviewRadioButtonTests(WpfStaFixture sta)
{
    [Theory]
    [InlineData(AntlerRemedyScope.ThisNpc)]
    [InlineData(AntlerRemedyScope.WholeMod)]
    public Task ReopeningSettings_PreservesScopeAndKeepsBothPreviewsInSync(AntlerRemedyScope initial) =>
        sta.RunOnStaAsync(async () =>
        {
            using var guard = new StaticStateGuard();
            using var harness = new FrontendVmHarness(NpcChooserTestEnvironment.Invalid(), new Settings());
            using var vm = harness.Container.Resolve<VM_InternalMugshotPreview>();
            vm.RemedyScope.Should().Be(AntlerRemedyScope.ThisNpc);
            vm.RemedyScope = initial;
            int changes = 0;
            vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.RemedyScope)) changes++; };

            // Settings recreates the view while the previous one can still be bound.
            // Bind just the compiled remedy row so neither preview needs a GL surface.
            async Task<RadioButton[]> BindPreview()
            {
                var panel = new UC_InternalMugshotPreview().AntlerRemedyScopePanel;
                panel.DataContext = vm;
                await panel.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                return panel.Children.OfType<RadioButton>().ToArray();
            }

            var previous = await BindPreview();
            var current = await BindPreview();
            void AssertScope(AntlerRemedyScope expected)
            {
                vm.RemedyScope.Should().Be(expected);
                var wholeMod = expected == AntlerRemedyScope.WholeMod;
                foreach (var row in new[] { previous, current })
                    row.Select(button => button.IsChecked).Should().Equal(!wholeMod, wholeMod);
            }

            changes.Should().Be(0, "attaching the second preview must not write a new scope");
            AssertScope(initial);
            var selected = current.Single(b => b.IsChecked == true);
            var other = current.Single(b => b.IsChecked == false);
            other.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            AssertScope(initial == AntlerRemedyScope.ThisNpc ? AntlerRemedyScope.WholeMod : AntlerRemedyScope.ThisNpc);
            selected.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            AssertScope(initial);
            selected.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
            changes.Should().Be(2, "an automatic uncheck must not select the opposite scope");
            vm.RemedyScope.Should().Be(initial);
        });
}
