#include "pch.h"
#include <winrt/Microsoft.Terminal.Settings.Model.h>
#include "../TerminalApp/ShortcutActionDispatch.h"
#include "../TerminalSettingsModel/ActionAndArgs.h"
#include "../TerminalSettingsModel/ActionArgs.h"
#include <TraceLoggingProvider.h>

// Non-shipped link dependency only. Never registered and not a policy substitute.
TRACELOGGING_DEFINE_PROVIDER(g_hTerminalAppProvider, "Connector.DispatchFixture",
    (0x8476651a, 0xac21, 0x4cdb, 0x85, 0x01, 0x53, 0xef, 0x7d, 0x67, 0x10, 0x99));

namespace Model = winrt::Microsoft::Terminal::Settings::Model;
namespace Impl = Model::implementation;
using A = Model::ShortcutAction;
using namespace WEX::TestExecution;

namespace SettingsModelUnitTests
{
    class ConnectorDispatchTests
    {
        TEST_CLASS(ConnectorDispatchTests);
        TEST_METHOD(ActualDispatchRejectsDeniedActionAndWholeAggregate);
    };

    void ConnectorDispatchTests::ActualDispatchRejectsDeniedActionAndWholeAggregate()
    {
        auto dispatch = winrt::make_self<winrt::TerminalApp::implementation::ShortcutActionDispatch>();
        unsigned pasteCalls{}, deniedCalls{}, aggregateCalls{};
        dispatch->PasteText([&](auto&&, const Model::ActionEventArgs& args) { ++pasteCalls; args.Handled(true); });
        dispatch->RestartConnection([&](auto&&, const Model::ActionEventArgs& args) { ++deniedCalls; args.Handled(true); });
        dispatch->MultipleActions([&](auto&&, const Model::ActionEventArgs& args) { ++aggregateCalls; args.Handled(true); });

        const auto paste = winrt::make<Impl::ActionAndArgs>(A::PasteText);
        const auto denied = winrt::make<Impl::ActionAndArgs>(A::RestartConnection);
        VERIFY_IS_TRUE(dispatch->DoAction(paste));
        VERIFY_ARE_EQUAL(1u, pasteCalls);
        VERIFY_IS_FALSE(dispatch->DoAction(denied));
        VERIFY_ARE_EQUAL(0u, deniedCalls);

        const auto children = winrt::single_threaded_vector<Model::ActionAndArgs>({paste, denied});
        const auto args = winrt::make<Impl::MultipleActionsArgs>();
        args.Actions(children);
        const auto aggregate = winrt::make<Impl::ActionAndArgs>(A::MultipleActions, args);
        VERIFY_IS_FALSE(dispatch->DoAction(aggregate));
        VERIFY_ARE_EQUAL(0u, aggregateCalls);
        VERIFY_ARE_EQUAL(1u, pasteCalls);
        children.RemoveAtEnd();
        VERIFY_IS_TRUE(dispatch->DoAction(aggregate));
        VERIFY_ARE_EQUAL(1u, aggregateCalls);
        VERIFY_ARE_EQUAL(1u, pasteCalls);
        VERIFY_ARE_EQUAL(REGHANDLE{0}, g_hTerminalAppProvider->RegHandle);
    }
}
