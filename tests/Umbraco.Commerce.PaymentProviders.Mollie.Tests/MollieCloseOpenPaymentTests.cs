using System.Linq.Expressions;
using System.Net;
using System.Reflection;
using System.Text;
using Mollie.Api.Client;
using Mollie.Api.Models;
using Mollie.Api.Models.Payment.Request;
using NUnit.Framework;
using Umbraco.Commerce.Common;
using Umbraco.Commerce.Common.Logging;
using Umbraco.Commerce.Core.Api;
using Umbraco.Commerce.Core.Models;
using Umbraco.Commerce.Core.PaymentProviders;
using Umbraco.Commerce.Core.Services;

namespace Umbraco.Commerce.PaymentProviders.Mollie.Tests
{
    // Feature: Cancel the old Mollie payment when a started payment is reset or checkout restarts.
    // A stub HTTP handler stands in for the Mollie API, so nothing leaves the process.
    public class MollieCloseOpenPaymentTests
    {
        private const string OldPaymentId = "tr_old";
        private const string OrderNumber = "ORDER-1";
        private const string TestKey = "test_dummykey000000000000000000000";
        private const string LiveKey = "live_dummykey000000000000000000000";
        private const string PaymentUrl = "https://api.mollie.com/v2/payments/" + OldPaymentId;

        private StubMollie _mollie = null!;
        private CapturingLogger _logger = null!;
        private ILogger<MollieOneTimePaymentProviderV2> _loggerProxy = null!;

        [SetUp]
        public void SetUp()
        {
            _mollie = new StubMollie();
            _loggerProxy = DispatchProxy.Create<ILogger<MollieOneTimePaymentProviderV2>, CapturingLogger>();
            _logger = (CapturingLogger)(object)_loggerProxy;
        }

        // Scenario: a started payment is reset
        [Test]
        public async Task Given_A_Cancelable_Payment_When_Closing_Then_Mollie_Is_Asked_To_Cancel_That_Payment()
        {
            _mollie.Respond("GET", PaymentUrl, HttpStatusCode.OK, PaymentJson(OldPaymentId, cancelable: true));
            _mollie.Respond("DELETE", PaymentUrl, HttpStatusCode.OK, PaymentJson(OldPaymentId, cancelable: true));

            await NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            Assert.That(_mollie.Calls.Select(c => $"{c.Method} {c.Url}"), Is.EqualTo(new[] { $"GET {PaymentUrl}", $"DELETE {PaymentUrl}" }));
        }

        [Test]
        public async Task Given_Test_Settings_When_Closing_Then_The_Test_Key_Is_Used()
        {
            _mollie.Respond("GET", PaymentUrl, HttpStatusCode.OK, PaymentJson(OldPaymentId, cancelable: true));
            _mollie.Respond("DELETE", PaymentUrl, HttpStatusCode.OK, PaymentJson(OldPaymentId, cancelable: true));

            await NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            Assert.That(_mollie.Calls, Has.Count.EqualTo(2));
            Assert.That(_mollie.Calls.Select(c => c.Authorization), Is.All.EqualTo("Bearer " + TestKey));
        }

        [Test]
        public async Task Given_Live_Settings_When_Closing_Then_The_Live_Key_Is_Used()
        {
            _mollie.Respond("GET", PaymentUrl, HttpStatusCode.OK, PaymentJson(OldPaymentId, cancelable: true));
            _mollie.Respond("DELETE", PaymentUrl, HttpStatusCode.OK, PaymentJson(OldPaymentId, cancelable: true));
            MollieOneTimeSettingsV2 settings = NewSettings();
            settings.TestMode = false;

            await NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId, settings));

            Assert.That(_mollie.Calls.Select(c => c.Authorization), Is.All.EqualTo("Bearer " + LiveKey));
            Assert.That(_mollie.Calls, Has.Count.EqualTo(2));
        }

        [Test]
        public void Given_A_Cancelled_Token_When_Closing_Then_The_Token_Reaches_The_Mollie_Call()
        {
            _mollie.Respond("GET", PaymentUrl, HttpStatusCode.OK, PaymentJson(OldPaymentId, cancelable: true));
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            Assert.CatchAsync<OperationCanceledException>(() => NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId), cts.Token));
            Assert.That(_mollie.Calls, Is.Empty);
        }

        [TestCase(1)] // the get
        [TestCase(2)] // the cancel
        public void Given_A_Token_Cancelled_During_A_Mollie_Call_When_Closing_Then_That_Call_Observes_It(int call)
        {
            _mollie.Respond("GET", PaymentUrl, HttpStatusCode.OK, PaymentJson(OldPaymentId, cancelable: true));
            _mollie.Respond("DELETE", PaymentUrl, HttpStatusCode.OK, PaymentJson(OldPaymentId, cancelable: true));
            using var cts = new CancellationTokenSource();
            _mollie.CancelDuringCall = (call, cts);

            Assert.CatchAsync<OperationCanceledException>(() => NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId), cts.Token));
            Assert.That(_mollie.Calls, Has.Count.EqualTo(call));
        }

        [Test]
        public async Task Given_No_Payment_Id_When_Closing_Then_No_Http_Call_Is_Made()
        {
            await NewProvider().CloseOpenPaymentAsync(NewContext(null));

            Assert.That(_mollie.Calls, Is.Empty);
        }

        [Test]
        public async Task Given_A_Blank_Payment_Id_When_Closing_Then_No_Http_Call_Is_Made()
        {
            await NewProvider().CloseOpenPaymentAsync(NewContext("  "));

            Assert.That(_mollie.Calls, Is.Empty);
        }

        // Scenario: Mollie can't cancel the payment
        [Test]
        public async Task Given_A_Payment_That_Is_Not_Cancelable_When_Closing_Then_Mollie_Is_Not_Asked_To_Cancel_It()
        {
            _mollie.Respond("GET", PaymentUrl, HttpStatusCode.OK, PaymentJson(OldPaymentId, cancelable: false));

            await NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            Assert.That(_mollie.Calls.Select(c => c.Method), Is.EqualTo(new[] { "GET" }));
        }

        [Test]
        public async Task Given_A_Payment_That_Is_Not_Cancelable_When_Closing_Then_Information_Names_The_Order_And_Not_The_Payment()
        {
            _mollie.Respond("GET", PaymentUrl, HttpStatusCode.OK, PaymentJson(OldPaymentId, cancelable: false));

            await NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            Assert.That(_logger.Entries.Count(e => e.Method == "Info" && e.Args.Contains(OrderNumber)), Is.EqualTo(1));
            AssertPaymentIdOnlyLoggedAtDebug(OldPaymentId);
            Assert.That(_logger.Entries.Any(e => e.Method == "Debug" && e.Args.Contains(OldPaymentId)), Is.True);
        }

        [Test]
        public async Task Given_A_422_On_Cancel_When_Closing_Then_It_Does_Not_Throw_And_Logs_Information()
        {
            _mollie.Respond("GET", PaymentUrl, HttpStatusCode.OK, PaymentJson(OldPaymentId, cancelable: true));
            _mollie.Respond("DELETE", PaymentUrl, HttpStatusCode.UnprocessableEntity, ErrorJson(422));

            await NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            Assert.That(_logger.Entries.Count(e => e.Method == "Info" && e.Args.Contains(OrderNumber)), Is.EqualTo(1));
            AssertPaymentIdOnlyLoggedAtDebug(OldPaymentId);
        }

        [Test]
        public async Task Given_A_404_On_Cancel_When_Closing_Then_It_Does_Not_Throw_And_Logs_Information()
        {
            _mollie.Respond("GET", PaymentUrl, HttpStatusCode.OK, PaymentJson(OldPaymentId, cancelable: true));
            _mollie.Respond("DELETE", PaymentUrl, HttpStatusCode.NotFound, ErrorJson(404));

            await NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            Assert.That(_logger.Entries.Count(e => e.Method == "Info" && e.Args.Contains(OrderNumber)), Is.EqualTo(1));
            AssertPaymentIdOnlyLoggedAtDebug(OldPaymentId);
        }

        [Test]
        public async Task Given_A_Payment_Mollie_Does_Not_Know_When_Closing_Then_It_Does_Not_Throw_Or_Cancel_And_Logs_Information()
        {
            _mollie.Respond("GET", PaymentUrl, HttpStatusCode.NotFound, ErrorJson(404));

            await NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            Assert.That(_mollie.Calls.Select(c => c.Method), Is.EqualTo(new[] { "GET" }));
            Assert.That(_logger.Entries.Count(e => e.Method == "Info" && e.Args.Contains(OrderNumber)), Is.EqualTo(1));
            AssertPaymentIdOnlyLoggedAtDebug(OldPaymentId);
        }

        // Scenario: any other failure is not "nothing to close"
        [TestCase(HttpStatusCode.InternalServerError)]
        [TestCase(HttpStatusCode.Unauthorized)]
        [TestCase(HttpStatusCode.Gone)] // Mollie documents no 410 for these endpoints
        public void Given_Another_Failure_On_Get_When_Closing_Then_It_Is_Thrown(HttpStatusCode status)
        {
            _mollie.Respond("GET", PaymentUrl, status, ErrorJson((int)status));

            Assert.ThrowsAsync<MollieApiException>(() => NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId)));
        }

        [TestCase(HttpStatusCode.InternalServerError)]
        [TestCase(HttpStatusCode.Forbidden)]
        [TestCase(HttpStatusCode.Gone)]
        public void Given_Another_Failure_On_Cancel_When_Closing_Then_It_Is_Thrown(HttpStatusCode status)
        {
            _mollie.Respond("GET", PaymentUrl, HttpStatusCode.OK, PaymentJson(OldPaymentId, cancelable: true));
            _mollie.Respond("DELETE", PaymentUrl, status, ErrorJson((int)status));

            Assert.ThrowsAsync<MollieApiException>(() => NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId)));
        }

        // The status is nullable ("if available"): a result without one is not "nothing to cancel", and reading it must not throw.
        [Test]
        public void Given_A_Result_Without_A_Status_Then_It_Is_Not_Nothing_To_Cancel()
        {
            var result = new MollieResult { Success = false, HttpStatusCode = null };

            Assert.That(() => MollieOneTimePaymentProviderV2.IsNotFound(result), Throws.Nothing);
            Assert.That(MollieOneTimePaymentProviderV2.IsNotFound(result), Is.False);
            Assert.That(() => MollieOneTimePaymentProviderV2.IsNotFoundOrUnprocessable(result), Throws.Nothing);
            Assert.That(MollieOneTimePaymentProviderV2.IsNotFoundOrUnprocessable(result), Is.False);
        }

        [TestCase(HttpStatusCode.NotFound, true, true)]
        [TestCase(HttpStatusCode.UnprocessableEntity, false, true)]
        [TestCase(HttpStatusCode.Gone, false, false)]
        [TestCase(HttpStatusCode.InternalServerError, false, false)]
        public void Given_A_Status_Then_Only_The_Documented_Ones_Are_Nothing_To_Cancel(HttpStatusCode status, bool notFound, bool notFoundOrUnprocessable)
        {
            var result = new MollieResult { Success = false, HttpStatusCode = status };

            Assert.That(MollieOneTimePaymentProviderV2.IsNotFound(result), Is.EqualTo(notFound));
            Assert.That(MollieOneTimePaymentProviderV2.IsNotFoundOrUnprocessable(result), Is.EqualTo(notFoundOrUnprocessable));
        }

        // Scenario: the stored id is not a plain path segment
        [TestCase("a/b", "a%2Fb")]
        [TestCase("a?b=1", "a%3Fb%3D1")]
        [TestCase("a b", "a%20b")]
        [TestCase("a#b", "a%23b")]
        public async Task Given_An_Id_With_Reserved_Characters_When_Closing_Then_It_Is_Sent_Escaped_As_One_Path_Segment(string id, string escaped)
        {
            _mollie.RespondAny(HttpStatusCode.OK, PaymentJson(id, cancelable: true));

            await NewProvider().CloseOpenPaymentAsync(NewContext(id));

            Assert.That(_mollie.Calls.Select(c => c.Url), Is.All.EqualTo("https://api.mollie.com/v2/payments/" + escaped));
            Assert.That(_mollie.Calls, Has.Count.EqualTo(2));
        }

        [TestCase(".")]
        [TestCase("..")]
        public void Given_A_Dot_Segment_Id_When_Closing_Then_It_Is_Rejected_Without_A_Request(string id)
        {
            Assert.ThrowsAsync<ArgumentException>(() => NewProvider().CloseOpenPaymentAsync(NewContext(id)));
            Assert.That(_mollie.Calls, Is.Empty);
        }

        // Scenario: checkout restarts
        [Test]
        public async Task Given_A_Cancelable_Old_Payment_When_A_New_Form_Is_Built_Then_It_Is_Cancelled_Before_The_New_Payment_Is_Created()
        {
            QueueFormResponses(oldCancelable: true);

            PaymentFormResult result = await NewProvider().GenerateFormAsync(NewContext(OldPaymentId));

            Assert.That(_mollie.Calls.Select(c => $"{c.Method} {c.Url}"), Is.EqualTo(new[]
            {
                $"GET {PaymentUrl}",
                $"DELETE {PaymentUrl}",
                "POST https://api.mollie.com/v2/payments",
            }));
            Assert.That(result.MetaData["molliePaymentId"], Is.EqualTo("tr_new"));
        }

        [Test]
        public async Task Given_An_Old_Payment_When_A_New_Form_Is_Built_Then_The_Cancel_Uses_The_Settings_Key()
        {
            QueueFormResponses(oldCancelable: true);

            await NewProvider().GenerateFormAsync(NewContext(OldPaymentId));

            Assert.That(_mollie.Calls.Where(c => c.Url == PaymentUrl).ToList(), Has.Count.EqualTo(2));
            Assert.That(_mollie.Calls.Where(c => c.Url == PaymentUrl).Select(c => c.Authorization), Is.All.EqualTo("Bearer " + TestKey));
        }

        [Test]
        public async Task Given_No_Old_Payment_When_A_New_Form_Is_Built_Then_Nothing_Is_Cancelled()
        {
            QueueFormResponses(oldCancelable: null);

            await NewProvider().GenerateFormAsync(NewContext(null));

            Assert.That(_mollie.Calls.Select(c => c.Method), Is.EqualTo(new[] { "POST" }));
        }

        [Test]
        public async Task Given_An_Old_Payment_That_Is_Not_Cancelable_When_A_New_Form_Is_Built_Then_It_Is_Not_Cancelled_And_No_Warning_Is_Logged()
        {
            QueueFormResponses(oldCancelable: false);

            await NewProvider().GenerateFormAsync(NewContext(OldPaymentId));

            Assert.That(_mollie.Calls.Select(c => c.Method), Is.EqualTo(new[] { "GET", "POST" }));
            Assert.That(_logger.Entries.Any(e => e.Method == "Warn"), Is.False);
        }

        // Scenario: Mollie refuses to cancel the old payment
        [Test]
        public async Task Given_A_Failed_Cancel_When_A_New_Form_Is_Built_Then_A_New_Form_Is_Returned()
        {
            _mollie.Respond("GET", PaymentUrl, HttpStatusCode.InternalServerError, ErrorJson(500));
            _mollie.Respond("POST", "https://api.mollie.com/v2/payments", HttpStatusCode.Created, PaymentJson("tr_new", cancelable: true));

            PaymentFormResult result = await NewProvider().GenerateFormAsync(NewContext(OldPaymentId));

            Assert.That(result.Form.Action, Is.EqualTo("https://www.mollie.com/checkout/tr_new"));
        }

        [Test]
        public async Task Given_A_Failed_Cancel_When_A_New_Form_Is_Built_Then_A_Warning_Names_The_Order_And_Not_The_Payment()
        {
            _mollie.Respond("GET", PaymentUrl, HttpStatusCode.InternalServerError, ErrorJson(500));
            _mollie.Respond("POST", "https://api.mollie.com/v2/payments", HttpStatusCode.Created, PaymentJson("tr_new", cancelable: true));

            await NewProvider().GenerateFormAsync(NewContext(OldPaymentId));

            Assert.That(_logger.Entries.Count(e => e.Method == "Warn" && e.Args.Contains(OrderNumber)), Is.EqualTo(1));
            AssertPaymentIdOnlyLoggedAtDebug(OldPaymentId);
            Assert.That(_logger.Entries.Any(e => e.Method == "Debug" && e.Args.Contains(OldPaymentId)), Is.True);
        }

        [Test]
        public async Task Given_A_Failure_Whose_Text_Carries_The_Payment_Id_When_A_New_Form_Is_Built_Then_The_Warning_Does_Not_Carry_It()
        {
            _mollie.ThrowOn("GET " + PaymentUrl, new HttpRequestException("Connection failed for " + PaymentUrl));
            _mollie.Respond("POST", "https://api.mollie.com/v2/payments", HttpStatusCode.Created, PaymentJson("tr_new", cancelable: true));

            await NewProvider().GenerateFormAsync(NewContext(OldPaymentId));

            Assert.That(_logger.Entries.Count(e => e.Method == "Warn" && e.Args.Contains(OrderNumber)), Is.EqualTo(1));
            AssertPaymentIdOnlyLoggedAtDebug(OldPaymentId);
            Assert.That(_logger.Entries.Any(e => e.Method == "Debug" && e.Args.Any(a => a is Exception)), Is.True);
        }

        [Test]
        public async Task Given_A_Dot_Segment_Id_When_A_New_Form_Is_Built_Then_A_Form_Is_Returned_And_A_Warning_Logged()
        {
            _mollie.Respond("POST", "https://api.mollie.com/v2/payments", HttpStatusCode.Created, PaymentJson("tr_new", cancelable: true));

            PaymentFormResult result = await NewProvider().GenerateFormAsync(NewContext(".."));

            Assert.That(result.Form.Action, Is.EqualTo("https://www.mollie.com/checkout/tr_new"));
            Assert.That(_logger.Entries.Count(e => e.Method == "Warn" && e.Args.Contains(OrderNumber)), Is.EqualTo(1));
            AssertPaymentIdOnlyLoggedAtDebug("..");
            Assert.That(_mollie.Calls.Select(c => c.Method), Is.EqualTo(new[] { "POST" }));
        }

        [Test]
        public async Task Given_A_Timeout_On_The_Old_Payment_When_A_New_Form_Is_Built_Then_A_Warning_Is_Logged_And_The_Form_Is_Still_Built()
        {
            // HttpClient reports its own timeout as a TaskCanceledException while the caller's token is not cancelled.
            _mollie.ThrowOn("GET " + PaymentUrl, new TaskCanceledException("The request timed out"));
            _mollie.Respond("POST", "https://api.mollie.com/v2/payments", HttpStatusCode.Created, PaymentJson("tr_new", cancelable: true));

            PaymentFormResult result = await NewProvider().GenerateFormAsync(NewContext(OldPaymentId));

            Assert.That(result.Form.Action, Is.EqualTo("https://www.mollie.com/checkout/tr_new"));
            Assert.That(_mollie.Calls.Select(c => c.Method), Is.EqualTo(new[] { "GET", "POST" }));
            Assert.That(_logger.Entries.Count(e => e.Method == "Warn" && e.Args.Contains(OrderNumber)), Is.EqualTo(1));
            AssertPaymentIdOnlyLoggedAtDebug(OldPaymentId);
        }

        [Test]
        public void Given_The_Caller_Token_Is_Cancelled_When_A_New_Form_Is_Built_Then_The_Cancellation_Propagates()
        {
            _mollie.Respond("GET", PaymentUrl, HttpStatusCode.OK, PaymentJson(OldPaymentId, cancelable: true));
            _mollie.Respond("POST", "https://api.mollie.com/v2/payments", HttpStatusCode.Created, PaymentJson("tr_new", cancelable: true));
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            Assert.CatchAsync<OperationCanceledException>(() => NewProvider().GenerateFormAsync(NewContext(OldPaymentId), cts.Token));
            Assert.That(_logger.Entries.Any(e => e.Method == "Warn"), Is.False);
            Assert.That(_mollie.Calls.Select(c => c.Method), Does.Not.Contain("POST"));
        }

        private void QueueFormResponses(bool? oldCancelable)
        {
            if (oldCancelable.HasValue)
            {
                _mollie.Respond("GET", PaymentUrl, HttpStatusCode.OK, PaymentJson(OldPaymentId, oldCancelable.Value));
                if (oldCancelable.Value)
                {
                    _mollie.Respond("DELETE", PaymentUrl, HttpStatusCode.OK, PaymentJson(OldPaymentId, true));
                }
            }

            _mollie.Respond("POST", "https://api.mollie.com/v2/payments", HttpStatusCode.Created, PaymentJson("tr_new", cancelable: true));
        }

        private static string PaymentJson(string id, bool cancelable) => $$"""
            {
              "resource": "payment",
              "id": "{{id}}",
              "mode": "test",
              "createdAt": "2026-11-02T13:13:37+00:00",
              "status": "open",
              "isCancelable": {{(cancelable ? "true" : "false")}},
              "amount": { "currency": "EUR", "value": "100.00" },
              "description": "ORDER-1",
              "method": "ideal",
              "profileId": "pfl_QkEhN94Ba",
              "sequenceType": "oneoff",
              "redirectUrl": "https://example.com/callback?redirect=true",
              "_links": {
                "self": { "href": "https://api.mollie.com/v2/payments/{{id}}", "type": "application/hal+json" },
                "checkout": { "href": "https://www.mollie.com/checkout/{{id}}", "type": "text/html" }
              }
            }
            """;

        private static string ErrorJson(int status) => $$"""
            { "status": {{status}}, "title": "Error", "detail": "Stubbed error" }
            """;

        private MollieOneTimePaymentProviderV2 NewProvider() => new StubbedProvider(CreateCommerceContext(), _loggerProxy, _mollie);

        private static MollieOneTimeSettingsV2 NewSettings() => new()
        {
            TestMode = true,
            TestApiKey = TestKey,
            LiveApiKey = LiveKey,
            ContinueUrl = "https://shop.test/continue",
            CancelUrl = "https://shop.test/cancel",
            ErrorUrl = "https://shop.test/error",
        };

        private sealed class StubbedProvider(UmbracoCommerceContext ctx, ILogger<MollieOneTimePaymentProviderV2> logger, StubMollie mollie)
            : MollieOneTimePaymentProviderV2(ctx, logger)
        {
            internal override PaymentClient CreatePaymentClient(string apiKey) => new(apiKey, new HttpClient(mollie, disposeHandler: false));
        }

        // Answers each request from a script of (verb, url) -> response, and records what was sent.
        private sealed class StubMollie : HttpMessageHandler
        {
            private readonly Dictionary<string, (HttpStatusCode Status, string Body)> _script = [];
            private (HttpStatusCode Status, string Body)? _any;

            public List<(string Method, string Url, string? Authorization)> Calls { get; } = [];

            // Cancels the token while this call is in flight, then waits: the call only ends if it was given that token.
            public (int Call, CancellationTokenSource Source)? CancelDuringCall { get; set; }

            private readonly Dictionary<string, Exception> _throws = [];

            public void ThrowOn(string methodAndUrl, Exception exception) => _throws[methodAndUrl] = exception;

            public void Respond(string method, string url, HttpStatusCode status, string body) => _script[method + " " + url] = (status, body);

            public void RespondAny(HttpStatusCode status, string body) => _any = (status, body);

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string method = request.Method.Method;
                string url = request.RequestUri!.AbsoluteUri;
                Calls.Add((method, url, request.Headers.Authorization?.ToString()));
                if (CancelDuringCall is { } cancelDuring && Calls.Count == cancelDuring.Call)
                {
                    await cancelDuring.Source.CancelAsync();
                    await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                    throw new InvalidOperationException("The cancellation token did not reach the call");
                }

                if (_throws.TryGetValue(method + " " + url, out Exception? toThrow))
                {
                    throw toThrow;
                }

                (HttpStatusCode Status, string Body) response = _script.TryGetValue(method + " " + url, out var scripted)
                    ? scripted
                    : _any ?? throw new InvalidOperationException($"Unexpected request {method} {url}");

                return new HttpResponseMessage(response.Status)
                {
                    Content = new StringContent(response.Body, Encoding.UTF8, "application/hal+json"),
                };
            }
        }

        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        private static T Create<T>(params object?[] args) => (T)Activator.CreateInstance(typeof(T), Flags, null, args, null)!;

        private static void Set(object target, string property, object? value)
            => target.GetType().GetProperty(property, Flags)!.SetValue(target, value);

        // Core's order and context types have internal constructors, so build them by reflection.
        private static PaymentProviderContext<MollieOneTimeSettingsV2> NewContext(string? paymentId, MollieOneTimeSettingsV2? settings = null)
        {
            var state = Create<OrderState>(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), true);
            Set(state, nameof(OrderState.OrderNumber), OrderNumber);
            Set(state, nameof(OrderState.PaymentCountryId), CountryId);
            Set(state, nameof(OrderState.PaymentMethodId), Guid.NewGuid());
            Set(state, nameof(OrderState.TransactionAmount), ReadOnlyOrderTransactionAmount.ZeroValue(state.CurrencyId));
            if (paymentId != null)
            {
                state.Properties.Add("molliePaymentId", new PropertyValue(paymentId));
            }

            var order = Create<OrderReadOnly>(state);

            // Core always passes empty URLs to the hook.
            var urls = Create<PaymentProviderUrlsContext>(string.Empty, string.Empty, string.Empty, string.Empty);
            var baseCtx = Create<PaymentProviderContext>(order, new Dictionary<string, string>(), urls);

            return Create<PaymentProviderContext<MollieOneTimeSettingsV2>>(baseCtx, settings ?? NewSettings());
        }

        private static readonly Guid CountryId = Guid.NewGuid();

        private static UmbracoCommerceContext CreateCommerceContext()
        {
            var factory = DispatchProxy.Create<IFactory, FakeFactory>();
            var services = new UmbracoCommerceServiceContext(factory);
            return new UmbracoCommerceContext(new Lazy<UmbracoCommerceServiceContext>(services), null!, null!, null!, null!, null!, null!);
        }

        // Answers the few Core service calls GenerateFormAsync makes before it talks to Mollie.
        private class FakeFactory : DispatchProxy
        {
            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                // GetInstance<Lazy<TService>>() -> a Lazy that builds a fake TService on demand.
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
                    "GetCountryAsync" => Country(),
                    "GetCurrencyAsync" => Currency(),
                    "GetPaymentMethodAsync" => PaymentMethod(),
                    _ => throw new NotSupportedException(targetMethod.Name),
                };

                Type taskResult = targetMethod.ReturnType.GetGenericArguments()[0];
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(taskResult).Invoke(null, [result]);
            }

            private static CountryReadOnly Country()
            {
                var state = Create<CountryState>(Guid.NewGuid());
                Set(state, nameof(CountryState.Code), "nl");
                Set(state, nameof(CountryState.Name), "Netherlands");
                return Create<CountryReadOnly>(state);
            }

            private static CurrencyReadOnly Currency()
            {
                var state = Create<CurrencyState>(Guid.NewGuid());
                Set(state, nameof(CurrencyState.Code), "eur");
                Set(state, nameof(CurrencyState.Name), "Euro");
                return Create<CurrencyReadOnly>(state);
            }

            private static PaymentMethodReadOnly PaymentMethod()
            {
                var state = Create<PaymentMethodState>(Guid.NewGuid(), "mollie");
                return Create<PaymentMethodReadOnly>(state);
            }
        }

        // Arguments are compared by equality elsewhere, so check their text here, which covers exceptions and their inner exceptions.
        private void AssertPaymentIdOnlyLoggedAtDebug(string paymentId)
        {
            IEnumerable<string> aboveDebug = _logger.Entries
                .Where(e => e.Method != "Debug")
                .SelectMany(e => e.Args)
                .Select(a => a?.ToString() ?? string.Empty);

            Assert.That(aboveDebug.Where(text => text.Contains(paymentId)), Is.Empty);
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
