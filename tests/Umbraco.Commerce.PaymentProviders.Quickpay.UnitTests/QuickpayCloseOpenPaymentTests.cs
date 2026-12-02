using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using FluentAssertions;
using Flurl.Http;
using Flurl.Http.Testing;
using Umbraco.Commerce.Common;
using Umbraco.Commerce.Common.Logging;
using Umbraco.Commerce.Core.Api;
using Umbraco.Commerce.Core.Models;
using Umbraco.Commerce.Core.PaymentProviders;
using Umbraco.Commerce.Core.Services;
using Umbraco.Commerce.PaymentProviders.Quickpay.Api;
using Umbraco.Commerce.PaymentProviders.Quickpay.Api.Models;

namespace Umbraco.Commerce.PaymentProviders.Quickpay.UnitTests
{
    // Feature: Close the old Quickpay payment when a started payment is reset or checkout restarts.
    // Requests are intercepted by Flurl's HttpTest, so nothing leaves the process.
    public sealed class QuickpayCloseOpenPaymentTests : IDisposable
    {
        private const string OldPaymentId = "123456";
        private const string OrderNumber = "ORDER-1";
        private const string Host = "https://api.quickpay.net";
        private const string LinkUrl = Host + "/payments/" + OldPaymentId + "/link";
        private const string CancelUrl = Host + "/payments/" + OldPaymentId + "/cancel";

        private readonly HttpTest _http = new();
        private readonly ILogger<QuickpayCheckoutPaymentProvider> _loggerProxy = DispatchProxy.Create<ILogger<QuickpayCheckoutPaymentProvider>, CapturingLogger>();

        private CapturingLogger Logger => (CapturingLogger)(object)_loggerProxy;

        public void Dispose()
        {
            _http.Dispose();
            GC.SuppressFinalize(this);
        }

        private List<string> Calls => _http.CallLog.Select(c => $"{c.Request.Verb} {c.Request.Url.Path}").ToList();

        // Scenario: a started payment is reset
        [Fact]
        public async Task Given_An_Old_Payment_When_Closing_Then_The_Link_Is_Deleted_Then_The_Payment_Is_Cancelled()
        {
            _http.RespondWith(string.Empty, 204);
            _http.RespondWith(string.Empty, 202);

            await NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            Calls.Should().Equal($"DELETE /payments/{OldPaymentId}/link", $"POST /payments/{OldPaymentId}/cancel");
        }

        [Fact]
        public async Task Given_An_Old_Payment_When_Closing_Then_Each_Call_Is_Sent_Once_To_The_Live_Host()
        {
            _http.RespondWith(string.Empty, 204);
            _http.RespondWith(string.Empty, 202);

            await NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            _http.ShouldHaveCalled(LinkUrl).WithVerb(HttpMethod.Delete).Times(1);
            _http.ShouldHaveCalled(CancelUrl + "*").WithVerb(HttpMethod.Post).Times(1);
            _http.CallLog.Should().HaveCount(2);
        }

        [Fact]
        public async Task Given_Settings_When_Closing_Then_The_Api_Key_Is_Sent_On_Both_Calls()
        {
            _http.RespondWith(string.Empty, 204);
            _http.RespondWith(string.Empty, 202);
            string expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(":the-api-key"));

            await NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            _http.CallLog.Select(c => c.Request.Headers.FirstOrDefault("Authorization")).Should().Equal(expected, expected);
        }

        [Fact]
        public async Task Given_A_Cancelled_Token_When_Closing_Then_The_Token_Reaches_The_Quickpay_Call()
        {
            // Flurl's HttpTest ignores tokens, so step out of it. Outside HttpTest the client goes through
            // NoNetworkGuard, which throws OperationCanceledException for a cancelled token and another
            // exception otherwise, so a dropped token fails the spec instead of reaching Quickpay.
            _http.Dispose();
            using var cts = new CancellationTokenSource();
            await cts.CancelAsync();

            Func<Task> act = () => NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId), cts.Token);

            (await act.Should().ThrowAsync<Exception>()).Where(e => HasInner<OperationCanceledException>(e));
        }

        [Fact]
        public async Task Given_A_Token_Cancelled_While_Closing_Then_The_Token_Reaches_The_Cancel_Call()
        {
            // Outside HttpTest every call goes through NoNetworkGuard, which fails the link delete with an
            // ordinary exception and cancels the token as the cancel call arrives. The cancel only sees the
            // cancellation when the hook passes it the token.
            _http.Dispose();
            using var cts = new CancellationTokenSource();
            NoNetworkGuard.BeforeSend.Value = request =>
            {
                if (request.Method == HttpMethod.Post)
                {
                    cts.Cancel();
                }
            };

            Func<Task> act = () => NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId), cts.Token);

            (await act.Should().ThrowAsync<Exception>()).Where(e => HasInner<OperationCanceledException>(e));
            NoNetworkGuard.BeforeSend.Value = null;
        }

        // The payment id is stored on the order, so it is treated as a single path segment, whatever it contains.
        [Theory]
        [InlineData("a/b")]
        [InlineData("x?y=z")]
        [InlineData("x#y")]
        [InlineData("1?x")]
        public async Task Given_A_Payment_Id_With_Special_Characters_When_Closing_Then_Both_Requests_Stay_Under_The_Payments_Path(string paymentId)
        {
            _http.RespondWith(string.Empty, 204);
            _http.RespondWith(string.Empty, 202);

            await NewProvider().CloseOpenPaymentAsync(NewContext(paymentId));

            _http.CallLog.Should().HaveCount(2);
            foreach (FlurlCall call in _http.CallLog)
            {
                string path = call.HttpRequestMessage.RequestUri!.AbsolutePath;
                path.Should().StartWith("/payments/");
                path["/payments/".Length..path.LastIndexOf('/')].Should().NotBeEmpty().And.NotContain("/");
                call.HttpRequestMessage.RequestUri.Host.Should().Be("api.quickpay.net");
            }
        }

        [Theory]
        [InlineData("a/b", "/payments/a%2Fb/link", "/payments/a%2Fb/cancel")]
        [InlineData("1?x", "/payments/1%3Fx/link", "/payments/1%3Fx/cancel")]
        public async Task Given_A_Payment_Id_With_Special_Characters_When_Closing_Then_The_Id_Is_One_Escaped_Segment(string paymentId, string linkPath, string cancelPath)
        {
            _http.RespondWith(string.Empty, 204);
            _http.RespondWith(string.Empty, 202);

            await NewProvider().CloseOpenPaymentAsync(NewContext(paymentId));

            _http.CallLog.Select(c => c.HttpRequestMessage.RequestUri!.AbsolutePath).Should().Equal(linkPath, cancelPath);
        }

        [Theory]
        [InlineData("")]
        [InlineData("  ")]
        [InlineData(".")]
        [InlineData("..")]
        public async Task Given_A_Blank_Or_Dot_Segment_When_Calling_The_Client_Then_No_Request_Is_Made(string paymentId)
        {
            QuickpayClient client = new(new QuickpayClientConfig { BaseUrl = Host, Authorization = "k" });

            Func<Task> link = () => client.DeletePaymentLinkAsync(paymentId);
            Func<Task> cancel = () => client.CancelOpenPaymentAsync(paymentId);

            await link.Should().ThrowAsync<ArgumentException>();
            await cancel.Should().ThrowAsync<ArgumentException>();
            _http.CallLog.Should().BeEmpty();
        }

        [Theory]
        [InlineData(".")]
        [InlineData("..")]
        public async Task Given_A_Dot_Segment_As_Payment_Id_When_Closing_Then_The_Failure_Reaches_The_Caller_Without_A_Request(string paymentId)
        {
            Func<Task> act = () => NewProvider().CloseOpenPaymentAsync(NewContext(paymentId));

            await act.Should().ThrowAsync<Exception>();
            _http.CallLog.Should().BeEmpty();
        }

        [Fact]
        public async Task Given_No_Payment_Id_When_Closing_Then_No_Http_Call_Is_Made_And_Information_Is_Logged()
        {
            await NewProvider().CloseOpenPaymentAsync(NewContext(null));

            _http.CallLog.Should().BeEmpty();
            Logger.Entries.Should().ContainSingle(e => e.Method == "Info" && e.Args.Contains(OrderNumber));
        }

        [Fact]
        public async Task Given_Both_Close_Calls_Fail_When_Closing_Then_The_Aggregate_Names_The_Order_And_Not_The_Payment()
        {
            _http.RespondWith(string.Empty, 500);
            _http.RespondWith(string.Empty, 500);

            Func<Task> act = () => NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            (await act.Should().ThrowAsync<AggregateException>()).Which.Message
                .Should().StartWith($"Quickpay payment for order {OrderNumber} could not be closed");
        }

        [Fact]
        public async Task Given_A_Blank_Payment_Id_When_Closing_Then_No_Http_Call_Is_Made()
        {
            await NewProvider().CloseOpenPaymentAsync(NewContext("  "));

            _http.CallLog.Should().BeEmpty();
        }

        // Scenario: Quickpay has nothing to close (documented: link delete 400, cancel 400/403; unknown payment is undocumented)
        [Theory]
        [InlineData(400)]
        [InlineData(404)]
        [InlineData(409)]
        [InlineData(422)]
        public async Task Given_A_Nothing_To_Close_Status_On_Both_Calls_When_Closing_Then_It_Does_Not_Throw_And_Logs_Information(int status)
        {
            _http.RespondWith(string.Empty, status);
            _http.RespondWith(string.Empty, status);

            Func<Task> act = () => NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            await act.Should().NotThrowAsync();
            _http.CallLog.Should().HaveCount(2);
            Logger.Entries.Where(e => e.Method == "Info").Should().HaveCount(2).And.OnlyContain(e => e.Args.Contains(OrderNumber));
        }

        [Fact]
        public async Task Given_Quickpay_Has_Nothing_To_Close_When_Closing_Then_The_Payment_Id_Is_Only_Logged_At_Debug()
        {
            _http.RespondWith(string.Empty, 404);
            _http.RespondWith(string.Empty, 404);

            await NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            AssertPaymentIdOnlyLoggedAtDebug();
            Logger.Entries.Should().Contain(e => e.Method == "Debug" && e.Args.Contains(OldPaymentId));
        }

        [Fact]
        public async Task Given_A_400_On_The_Link_Delete_When_Closing_Then_The_Cancel_Is_Still_Sent()
        {
            _http.RespondWith(string.Empty, 400);
            _http.RespondWith(string.Empty, 202);

            await NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            Calls.Should().Equal($"DELETE /payments/{OldPaymentId}/link", $"POST /payments/{OldPaymentId}/cancel");
        }

        // A wrong api key (401) or missing permission (403) is not "nothing to close": it has to surface.
        [Theory]
        [InlineData(401)]
        [InlineData(403)]
        public async Task Given_A_Credentials_Error_On_Both_Calls_When_Closing_Then_Both_Calls_Are_Sent_And_The_Failure_Is_Thrown(int status)
        {
            _http.RespondWith(string.Empty, status);
            _http.RespondWith(string.Empty, status);

            Func<Task> act = () => NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            (await act.Should().ThrowAsync<AggregateException>()).Which.InnerExceptions.Should().OnlyContain(e => ((FlurlHttpException)e).StatusCode == status);
            _http.CallLog.Should().HaveCount(2);
        }

        [Theory]
        [InlineData(401)]
        [InlineData(403)]
        public async Task Given_A_Credentials_Error_On_The_Cancel_When_Closing_Then_The_Failure_Is_Thrown(int status)
        {
            _http.RespondWith(string.Empty, 204);
            _http.RespondWith(string.Empty, status);

            Func<Task> act = () => NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            (await act.Should().ThrowAsync<FlurlHttpException>()).Which.StatusCode.Should().Be(status);
            _http.CallLog.Should().HaveCount(2);
        }

        [Fact]
        public async Task Given_A_Server_Error_On_The_Link_Delete_When_Closing_Then_The_Cancel_Is_Still_Sent_And_The_Failure_Is_Thrown()
        {
            _http.RespondWith(string.Empty, 500);
            _http.RespondWith(string.Empty, 202);

            Func<Task> act = () => NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            (await act.Should().ThrowAsync<FlurlHttpException>()).Which.StatusCode.Should().Be(500);
            Calls.Should().Equal($"DELETE /payments/{OldPaymentId}/link", $"POST /payments/{OldPaymentId}/cancel");
        }

        [Fact]
        public async Task Given_A_Server_Error_On_The_Cancel_When_Closing_Then_The_Failure_Is_Thrown()
        {
            _http.RespondWith(string.Empty, 204);
            _http.RespondWith(string.Empty, 500);

            Func<Task> act = () => NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            (await act.Should().ThrowAsync<FlurlHttpException>()).Which.StatusCode.Should().Be(500);
            _http.CallLog.Should().HaveCount(2);
        }

        [Fact]
        public async Task Given_Server_Errors_On_Both_Calls_When_Closing_Then_Both_Failures_Are_Thrown()
        {
            _http.RespondWith(string.Empty, 500);
            _http.RespondWith(string.Empty, 503);

            Func<Task> act = () => NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            (await act.Should().ThrowAsync<AggregateException>()).Which.InnerExceptions.Should().HaveCount(2);
            _http.CallLog.Should().HaveCount(2);
        }

        [Fact]
        public async Task Given_A_Network_Failure_On_The_Link_Delete_When_Closing_Then_The_Cancel_Is_Still_Sent_And_The_Failure_Is_Thrown()
        {
            _http.SimulateException(new HttpRequestException("connection refused"));
            _http.RespondWith(string.Empty, 202);

            Func<Task> act = () => NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            await act.Should().ThrowAsync<FlurlHttpException>();
            _http.CallLog.Should().HaveCount(2);
        }

        [Fact(Skip = "Pending sandbox check (AC3): confirm against the Quickpay sandbox what delete-link and cancel answer for an already authorized, captured or unknown payment, and that a paid payment is not cancelled")]
        public void Given_A_Paid_Payment_When_Closing_Then_It_Is_Left_Alone()
        {
        }

        // Scenario: checkout restarts
        [Fact]
        public async Task Given_An_Old_Payment_When_A_New_Form_Is_Built_Then_The_Old_Payment_Is_Closed_Before_The_New_One_Is_Created()
        {
            QueueFormResponses(closeStatus: 204);

            await NewProvider().GenerateFormAsync(NewContext(OldPaymentId));

            Calls.Should().Equal(
                $"DELETE /payments/{OldPaymentId}/link",
                $"POST /payments/{OldPaymentId}/cancel",
                "POST /payments",
                "PUT /payments/999/link");
        }

        [Fact]
        public async Task Given_An_Old_Payment_When_A_New_Form_Is_Built_Then_The_Close_Calls_Use_The_Settings_Credentials()
        {
            QueueFormResponses(closeStatus: 204);
            string expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(":the-api-key"));

            await NewProvider().GenerateFormAsync(NewContext(OldPaymentId));

            _http.CallLog.Take(2).Select(c => c.Request.Headers.FirstOrDefault("Authorization")).Should().Equal(expected, expected);
        }

        [Fact]
        public async Task Given_No_Old_Payment_When_A_New_Form_Is_Built_Then_Nothing_Is_Closed()
        {
            QueueFormResponses(closeStatus: null);

            PaymentFormResult result = await NewProvider().GenerateFormAsync(NewContext(null));

            result.Form.Action.Should().Be("https://pay.quickpay.test/new");
            Calls.Should().Equal("POST /payments", "PUT /payments/999/link");
        }

        [Fact]
        public async Task Given_A_Matching_Payment_Hash_When_A_Form_Is_Built_Then_No_Request_Is_Made()
        {
            PaymentFormResult result = await NewProvider().GenerateFormAsync(NewContext(OldPaymentId, matchingHash: true));

            result.Form.Action.Should().Be("https://pay.quickpay.test/old");
            _http.CallLog.Should().BeEmpty();
        }

        // Scenario: Quickpay refuses to close the old payment
        [Fact]
        public async Task Given_Failed_Close_Calls_When_A_New_Form_Is_Built_Then_A_New_Form_Is_Returned()
        {
            QueueFormResponses(closeStatus: 500, cancelStatus: 500);

            PaymentFormResult result = await NewProvider().GenerateFormAsync(NewContext(OldPaymentId));

            result.Form.Action.Should().Be("https://pay.quickpay.test/new");
            result.MetaData["quickpayPaymentId"].Should().Be("999");
            _http.CallLog.Should().HaveCount(4);
        }

        [Fact]
        public async Task Given_Failed_Close_Calls_When_A_New_Form_Is_Built_Then_A_Warning_Names_The_Order_And_Not_The_Payment()
        {
            QueueFormResponses(closeStatus: 500, cancelStatus: 202);

            await NewProvider().GenerateFormAsync(NewContext(OldPaymentId));

            Logger.Entries.Should().ContainSingle(e => e.Method == "Warn" && e.Args.Contains(OrderNumber));
            AssertPaymentIdOnlyLoggedAtDebug();
            Logger.Entries.Should().Contain(e => e.Method == "Debug" && e.Args.Contains(OldPaymentId));
        }

        [Fact]
        public async Task Given_A_Timeout_On_The_Old_Payment_When_A_New_Form_Is_Built_Then_A_Warning_Is_Logged_And_The_Form_Is_Still_Built()
        {
            // HttpClient reports its own timeout as a cancellation while the caller's token is not cancelled.
            _http.SimulateException(new TaskCanceledException("The request timed out"));
            _http.RespondWith(string.Empty, 202);
            QueueCreateResponses();

            PaymentFormResult result = await NewProvider().GenerateFormAsync(NewContext(OldPaymentId));

            result.Form.Action.Should().Be("https://pay.quickpay.test/new");
            _http.CallLog.Should().HaveCount(4);
            Logger.Entries.Should().ContainSingle(e => e.Method == "Warn" && e.Args.Contains(OrderNumber));
            AssertPaymentIdOnlyLoggedAtDebug();
        }

        [Fact]
        public async Task Given_The_Caller_Token_Is_Cancelled_When_A_New_Form_Is_Built_Then_The_Cancellation_Propagates()
        {
            _http.Dispose();
            using var cts = new CancellationTokenSource();
            await cts.CancelAsync();

            Func<Task> act = () => NewProvider().GenerateFormAsync(NewContext(OldPaymentId), cts.Token);

            (await act.Should().ThrowAsync<Exception>()).Where(e => HasInner<OperationCanceledException>(e));
            Logger.Entries.Should().NotContain(e => e.Method == "Warn" || e.Method == "Error");
        }

        [Fact]
        public async Task Given_No_Old_Payment_When_A_New_Form_Is_Built_Then_Nothing_Is_Logged_About_Closing()
        {
            QueueFormResponses(closeStatus: null);

            await NewProvider().GenerateFormAsync(NewContext(null));

            Logger.Entries.Should().BeEmpty();
        }

        // Scenario: the old payment is already gone
        [Theory]
        [InlineData(400)]
        [InlineData(404)]
        [InlineData(409)]
        [InlineData(422)]
        public async Task Given_Quickpay_Has_Nothing_To_Close_When_A_New_Form_Is_Built_Then_A_Form_Is_Returned_Without_A_Warning(int status)
        {
            QueueFormResponses(closeStatus: status, cancelStatus: status);

            PaymentFormResult result = await NewProvider().GenerateFormAsync(NewContext(OldPaymentId));

            result.Form.Action.Should().Be("https://pay.quickpay.test/new");
            _http.CallLog.Should().HaveCount(4);
            Logger.Entries.Should().NotContain(e => e.Method == "Warn");
            Logger.Entries.Should().Contain(e => e.Method == "Info" && e.Args.Contains(OrderNumber));
            AssertPaymentIdOnlyLoggedAtDebug();
        }

        [Theory]
        [InlineData(401)]
        [InlineData(403)]
        public async Task Given_A_Credentials_Error_When_A_New_Form_Is_Built_Then_A_Warning_Is_Logged_And_The_Form_Is_Still_Built(int status)
        {
            QueueFormResponses(closeStatus: status, cancelStatus: status);

            PaymentFormResult result = await NewProvider().GenerateFormAsync(NewContext(OldPaymentId));

            result.Form.Action.Should().Be("https://pay.quickpay.test/new");
            _http.CallLog.Should().HaveCount(4);
            Logger.Entries.Should().ContainSingle(e => e.Method == "Warn" && e.Args.Contains(OrderNumber));
            AssertPaymentIdOnlyLoggedAtDebug();
        }

        private static bool HasInner<T>(Exception ex)
        {
            for (Exception? e = ex; e != null; e = e.InnerException)
            {
                if (e is T)
                {
                    return true;
                }
            }

            return false;
        }

        private void QueueCreateResponses()
        {
            _http.RespondWithJson(new { id = 999 });
            _http.RespondWithJson(new { url = "https://pay.quickpay.test/new" });
        }

        private void QueueFormResponses(int? closeStatus, int cancelStatus = 202)
        {
            if (closeStatus.HasValue)
            {
                _http.RespondWith(string.Empty, closeStatus.Value);
                _http.RespondWith(string.Empty, cancelStatus);
            }

            QueueCreateResponses();
        }

        private QuickpayCheckoutPaymentProvider NewProvider() => new(CreateCommerceContext(), _loggerProxy);

        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        private static T Create<T>(params object?[] args) => (T)Activator.CreateInstance(typeof(T), Flags, null, args, null)!;

        private static void Set(object target, string property, object? value)
            => target.GetType().GetProperty(property, Flags)!.SetValue(target, value);

        // Core's order and context types have internal constructors, so build them by reflection.
        private static PaymentProviderContext<QuickpayCheckoutSettings> NewContext(string? paymentId, bool matchingHash = false)
        {
            var state = Create<OrderState>(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), true);
            Set(state, nameof(OrderState.OrderNumber), OrderNumber);
            Set(state, nameof(OrderState.ShippingMethodId), Guid.NewGuid());
            Set(state, nameof(OrderState.TransactionAmount), ReadOnlyOrderTransactionAmount.ZeroValue(state.CurrencyId));
            if (paymentId != null)
            {
                state.Properties.Add("quickpayPaymentId", new PropertyValue(paymentId));
            }

            if (matchingHash)
            {
                state.Properties.Add("quickpayPaymentHash", new PropertyValue(Convert.ToBase64String(Encoding.UTF8.GetBytes(paymentId + OrderNumber + "DKK" + 0))));
                state.Properties.Add("quickpayPaymentLinkHash", new PropertyValue(Convert.ToBase64String(Encoding.UTF8.GetBytes("https://pay.quickpay.test/old"))));
            }

            var order = Create<OrderReadOnly>(state);
            var urls = Create<PaymentProviderUrlsContext>("https://shop.test/continue", "https://shop.test/cancel", "https://shop.test/error", "https://shop.test/callback");
            var baseCtx = Create<PaymentProviderContext>(order, new Dictionary<string, string>(), urls);

            return Create<PaymentProviderContext<QuickpayCheckoutSettings>>(baseCtx, new QuickpayCheckoutSettings { ApiKey = "the-api-key", PrivateKey = "pk" });
        }

        private static UmbracoCommerceContext CreateCommerceContext()
        {
            var factory = DispatchProxy.Create<IFactory, FakeFactory>();
            var services = new UmbracoCommerceServiceContext(factory);
            return new UmbracoCommerceContext(new Lazy<UmbracoCommerceServiceContext>(services), null!, null!, null!, null!, null!, null!);
        }

        // Answers the few Core service calls GenerateFormAsync makes before it talks to Quickpay.
        private class FakeFactory : DispatchProxy
        {
            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                Type lazyType = targetMethod!.GetGenericArguments()[0];
                Type serviceType = lazyType.GetGenericArguments()[0];
                object service = typeof(DispatchProxy).GetMethods()
                    .First(m => m.Name == nameof(Create) && m.GetGenericArguments().Length == 2)
                    .MakeGenericMethod(serviceType, typeof(FakeService))
                    .Invoke(null, null)!;
                Delegate factory = Expression.Lambda(typeof(Func<>).MakeGenericType(serviceType), Expression.Constant(service, serviceType)).Compile();
                return Activator.CreateInstance(lazyType, factory);
            }
        }

        private class FakeService : DispatchProxy
        {
            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                object? result = targetMethod!.Name switch
                {
                    "GetCurrencyAsync" => Currency(),
                    _ => throw new NotSupportedException(targetMethod.Name),
                };

                Type taskResult = targetMethod.ReturnType.GetGenericArguments()[0];
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(taskResult).Invoke(null, [result]);
            }

            private static CurrencyReadOnly Currency()
            {
                var state = Create<CurrencyState>(Guid.NewGuid());
                Set(state, nameof(CurrencyState.Code), "dkk");
                Set(state, nameof(CurrencyState.Name), "Danish krone");
                return Create<CurrencyReadOnly>(state);
            }
        }

        // Arguments are compared by equality elsewhere, so check their text here, which covers exceptions and their inner exceptions.
        private void AssertPaymentIdOnlyLoggedAtDebug()
        {
            IEnumerable<string> aboveDebug = Logger.Entries
                .Where(e => e.Method != "Debug")
                .SelectMany(e => e.Args)
                .Select(a => a?.ToString() ?? string.Empty);

            aboveDebug.Should().NotContain(text => text.Contains(OldPaymentId));
        }

        private class CapturingLogger : DispatchProxy
        {
            public List<(string Method, object?[] Args)> Entries { get; } = [];

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                if (targetMethod!.Name != "IsEnabled")
                {
                    Entries.Add((targetMethod.Name, Flatten(args)));
                }

                return targetMethod.ReturnType == typeof(bool) ? true : null;
            }

            private static object?[] Flatten(object?[]? args)
                => (args ?? []).SelectMany(a => a is object?[] arr ? arr : [a]).ToArray();
        }
    }
}
