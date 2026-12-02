using System;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Flurl.Http;
using Umbraco.Commerce.PaymentProviders.Quickpay.Api.Models;

namespace Umbraco.Commerce.PaymentProviders.Quickpay.Api
{
    public class QuickpayClient
    {
        private QuickpayClientConfig _config;

        public QuickpayClient(QuickpayClientConfig config)
        {
            _config = config;
        }

        public async Task<QuickpayPayment> CreatePaymentAsync(QuickpayPaymentRequest data, CancellationToken cancellationToken = default)
        {
            return await RequestAsync("/payments", async (req, ct) => await req
                .WithHeader("Content-Type", "application/json")
                .PostJsonAsync(data, cancellationToken: ct)
                .ReceiveJson<QuickpayPayment>().ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
        }

        public async Task<PaymentLinkUrl> CreatePaymentLinkAsync(string paymentId, QuickpayPaymentLinkRequest data, CancellationToken cancellationToken = default)
        {
            return await RequestAsync($"/payments/{paymentId}/link", async (req, ct) => await req
                .WithHeader("Content-Type", "application/json")
                .PutJsonAsync(data, cancellationToken: ct)
                .ReceiveJson<PaymentLinkUrl>().ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
        }

        public async Task<QuickpayPayment> GetPaymentAsync(string paymentId, CancellationToken cancellationToken = default)
        {
            return await RequestAsync($"/payments/{paymentId}", async (req, ct) => await req
                .GetJsonAsync<QuickpayPayment>(cancellationToken: ct).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
        }

        public async Task<QuickpayPayment> CancelPaymentAsync(string paymentId, CancellationToken cancellationToken = default)
        {
            return await RequestAsync($"/payments/{paymentId}/cancel", async (req, ct) => await req
                .WithHeader("Content-Type", "application/json")
                .SetQueryParam("synchronized", string.Empty)
                .PostJsonAsync(null, cancellationToken: ct)
                .ReceiveJson<QuickpayPayment>().ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Removes the payment link so the customer can no longer open it. Quickpay answers 204 No Content.
        /// </summary>
        internal async Task DeletePaymentLinkAsync(string paymentId, CancellationToken cancellationToken = default)
        {
            string segment = ToPathSegment(paymentId);

            await RequestAsync($"/payments/{segment}/link", async (req, ct) => await req
                .DeleteAsync(cancellationToken: ct).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Cancels the payment without reading the response body, unlike <see cref="CancelPaymentAsync"/> which returns the payment, and escapes the id as one path segment.
        /// Quickpay answers 202 Accepted.
        /// </summary>
        internal async Task CancelOpenPaymentAsync(string paymentId, CancellationToken cancellationToken = default)
        {
            string segment = ToPathSegment(paymentId);

            await RequestAsync($"/payments/{segment}/cancel", async (req, ct) => await req
                .WithHeader("Content-Type", "application/json")
                .SetQueryParam("synchronized", string.Empty)
                .PostJsonAsync(null, cancellationToken: ct).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
        }

        public async Task<QuickpayPayment> CapturePaymentAsync(string paymentId, object data, CancellationToken cancellationToken = default)
        {
            return await RequestAsync($"/payments/{paymentId}/capture", async (req, ct) => await req
                .WithHeader("Content-Type", "application/json")
                .SetQueryParam("synchronized", string.Empty)
                .PostJsonAsync(data, cancellationToken: ct)
                .ReceiveJson<QuickpayPayment>().ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
        }

        public async Task<QuickpayPayment> RefundPaymentAsync(string paymentId, object data, CancellationToken cancellationToken = default)
        {
            return await RequestAsync($"/payments/{paymentId}/refund", async (req, ct) => await req
                .WithHeader("Content-Type", "application/json")
                .SetQueryParam("synchronized", string.Empty)
                .PostJsonAsync(data, cancellationToken: ct)
                .ReceiveJson<QuickpayPayment>().ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
        }

        // The id is sent as one path segment. A dot segment would be resolved away by the URI
        // layer and move the request out of /payments/, so blank, "." and ".." are refused outright.
        private static string ToPathSegment(string paymentId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(paymentId);

            if (paymentId is "." or "..")
            {
                throw new ArgumentException("Payment id is not a valid path segment.", nameof(paymentId));
            }

            return Uri.EscapeDataString(paymentId);
        }

        private async Task<TResult> RequestAsync<TResult>(string url, Func<IFlurlRequest, CancellationToken, Task<TResult>> func, CancellationToken cancellationToken = default)
        {
            var result = default(TResult);

            try
            {
                FlurlRequest req = new FlurlRequest(_config.BaseUrl + url)
                        .WithSettings(x =>
                        {
                            var jsonSettings = new System.Text.Json.JsonSerializerOptions
                            {
                                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                                UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
                            };
                            x.JsonSerializer = new CustomFlurlJsonSerializer(jsonSettings);
                        })
                        .WithHeader("Accept-Version", "v10")
                        .WithHeader("Authorization", _config.Authorization);

                result = await func.Invoke(req, cancellationToken).ConfigureAwait(false);
            }
            catch (FlurlHttpException ex)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw;
            }

            return result;
        }
    }
}
