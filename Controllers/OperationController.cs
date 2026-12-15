using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Configuration;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using System.Web.Http;
using Newtonsoft.Json.Linq;

namespace geoproxy.Controllers
{
    public class OperationController : ApiController
    {
        public const string VersionSuffix = "-privatepreview";
        public const string PPEDFGeoUri = "https://geomaster.admin-waws-ppedf.windows-int.net:444/";

        private readonly static ConcurrentDictionary<string, MsiToken> _msiTokens = new ConcurrentDictionary<string, MsiToken>(StringComparer.OrdinalIgnoreCase);

        private class MsiToken
        {
            public string Token { get; set; }
            public DateTime ExpiredUtc { get; set; }
        }

        [HttpGet, HttpPost, HttpPut, HttpHead, HttpPatch, HttpOptions, HttpDelete]
        public async Task<HttpResponseMessage> Invoke(HttpRequestMessage requestMessage)
        {
            try
            {
                return await InvokeInternal(requestMessage);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceError(String.Format("{0} {1}, {2}", requestMessage.Method, requestMessage.RequestUri, ex.ToString()));

                var response = new HttpResponseMessage(HttpStatusCode.InternalServerError);
                var json = new JObject();
                json["code"] = (int)HttpStatusCode.InternalServerError;
                json["message"] = ex.ToString();
                response.Content = new StringContent(json.ToString(), Encoding.UTF8, "application/json");
                return response;
            }
        }

        private async Task<HttpResponseMessage> InvokeInternal(HttpRequestMessage requestMessage)
        {
            var baseUri = PPEDFGeoUri;
            var uri = requestMessage.RequestUri;
            var query = uri.ParseQueryString();
            var apiVersion = query["api-version"];
            if (String.IsNullOrEmpty(apiVersion))
            {
                throw new InvalidOperationException("api-version query string is missing!");
            }

            if (apiVersion.EndsWith(VersionSuffix, StringComparison.OrdinalIgnoreCase))
            {
                query["api-version"] = apiVersion.Substring(0, apiVersion.Length - VersionSuffix.Length);
            }
            else
            {
                query["api-version"] = apiVersion;
            }

            var stamp = query["stamp"];
            if (!String.IsNullOrEmpty(stamp))
            {
                baseUri = GetStampBaseUri(stamp);
                query.Remove("stamp");
            }
            else
            {
                stamp = requestMessage.Headers.GetHeader("x-geoproxy-stamp");
                if (!String.IsNullOrEmpty(stamp))
                {
                    baseUri = GetStampBaseUri(stamp);
                    requestMessage.Headers.Remove("x-geoproxy-stamp");
                }
                else
                {
                    var defaultStamp = Utils.GetDefaultStamp();
                    if (!String.IsNullOrEmpty(defaultStamp))
                    {
                        baseUri = GetStampBaseUri(defaultStamp);
                    }
                }
            }

            // user certificate
            var handler = new WebRequestHandler { AllowAutoRedirect = false };
            requestMessage.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetGeoProxyMSIToken(new Uri(baseUri)).ConfigureAwait(false));
            requestMessage.Headers.Remove("x-geoproxy-stampsub");
            requestMessage.Headers.Remove("x-geoproxy-stampcert");
            query.Remove("certauth");

            var client = new HttpClient(handler);

            requestMessage.RequestUri = new Uri(new Uri(baseUri), uri.AbsolutePath + '?' + query);
            if (!requestMessage.RequestUri.Host.EndsWith(".antares-test.windows-int.net", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Invalid stamp host '{requestMessage.RequestUri.Host}'.  Only *.antares-test.windows-int.net is allowed.");
            }

            requestMessage.Headers.Host = null;

            var strb = new StringBuilder();
            strb.AppendLine();
            strb.AppendLine("---------- Request -----------------------");
            strb.AppendLine(string.Format("{0} {1}", requestMessage.Method, requestMessage.RequestUri));

            DumpHeaders(strb, requestMessage.Headers);
            if (requestMessage.Content != null)
            {
                DumpHeaders(strb, requestMessage.Content.Headers);
            }

            // These header is defined by client/server policy.  Since we are forwarding, 
            // it does not apply to the communication from this node to next.   Remove them.
            RemoveConnectionHeaders(requestMessage.Headers);

            // This is to work around Server's side request message always has Content.
            // For non-null content, if we try to forward wiht say GET verb, HttpClient will fail protocol exception.
            // Workaround is to null out in such as.  Checking ContentType seems least disruptive.
            if (requestMessage.Content != null && requestMessage.Content.Headers.ContentType == null)
            {
                requestMessage.Content = null;
            }

            try
            {
                var response = await client.SendAsync(requestMessage);
                strb.AppendLine();
                strb.AppendLine("---------- Response -----------------------");
                strb.AppendLine(string.Format("StatusCode: {0}", response.StatusCode));

                DumpHeaders(strb, response.Headers);
                if (response.Content != null)
                {
                    DumpHeaders(strb, response.Content.Headers);
                }

                // These header is defined by client/server policy.  Since we are forwarding, 
                // it does not apply to the communication from this node to next.   Remove them.
                RemoveConnectionHeaders(response.Headers);

                Utils.WriteLine("{0} {1} {2}", requestMessage.Method, requestMessage.RequestUri, response.StatusCode);

                return response;
            }
            catch (Exception ex)
            {
                strb.AppendLine();
                strb.AppendLine("---------- Response -----------------------");
                strb.AppendLine(string.Format("Exception: {0}", ex));
                throw;
            }
            finally
            {
                strb.AppendLine();
                Utils.WriteLine(strb);
            }
        }

        private static async Task<string> GetGeoProxyMSIToken(Uri serviceUrl)
        {
            if (_msiTokens.TryGetValue(serviceUrl.Host, out var cached) && cached.ExpiredUtc > DateTime.UtcNow)
            {
                return cached.Token;
            }

            // curl "%MSI_ENDPOINT%?api-version=2017-09-01&resource=https://management.core.windows.net/&clientid=d4602a24-4b93-41c1-a15d-c2230ec88cd9" -v -H "Secret: %MSI_SECRET%"
            var stameName = await ResolveStampNameFromServiceUrlAsync(serviceUrl).ConfigureAwait(false);
            using (var client = new HttpClient())
            {
                var request = new HttpRequestMessage(HttpMethod.Get, $"{Environment.GetEnvironmentVariable("MSI_ENDPOINT")}?api-version=2017-09-01&resource=https://{stameName}.appservice.azure.com&clientid=d4602a24-4b93-41c1-a15d-c2230ec88cd9");
                request.Headers.TryAddWithoutValidation("Secret", Environment.GetEnvironmentVariable("MSI_SECRET"));
                using (var response = await client.SendAsync(request))
                {
                    response.EnsureSuccessStatusCode();
                    var json = await response.Content.ReadAsStringAsync();
                    var tokenObj = JObject.Parse(json);
                    var token = tokenObj["access_token"].ToString();
                    _msiTokens[serviceUrl.Host] = new MsiToken { Token = token, ExpiredUtc = DateTime.UtcNow.AddHours(1) };

                    foreach (var pair in _msiTokens.Where(kvp => kvp.Value.ExpiredUtc < DateTime.UtcNow).ToArray())
                    {
                        _msiTokens.TryRemove(pair.Key, out _);
                    }

                    return token;
                }
            }
        }

        public static async Task<string> ResolveStampNameFromServiceUrlAsync(Uri serviceUrl)
        {
            try
            {
                var entry = await Dns.GetHostEntryAsync(serviceUrl.Host).ConfigureAwait(false);
                if (string.IsNullOrEmpty(entry?.HostName))
                {
                    throw new InvalidOperationException($"{nameof(ResolveStampNameFromServiceUrlAsync)}: Dns.GetHostEntryAsync('{serviceUrl.Host}') returns null or empty HostName.");
                }

                var parts = entry.HostName.Split('.');
                if (parts.Length < 5)
                {
                    throw new InvalidOperationException($"{nameof(ResolveStampNameFromServiceUrlAsync)}: Dns.GetHostEntryAsync('{serviceUrl.Host}') returns invalid HostName '{entry.HostName}'.");
                }

                var stampName = parts[0];
                return stampName;
            }
            catch (Exception ex)
            {
                Utils.WriteLine(ex);
                throw;
            }
        }


        private static string GetStampBaseUri(string stamp)
        {
            if (Uri.TryCreate(stamp, UriKind.Absolute, out _))
            {
                return stamp;
            }

            if (stamp.Contains(':'))
            {
                return $"https://{stamp}/";
            }

            if (stamp.Contains('.'))
            {
                return $"https://{stamp}:444/";
            }

            return $"https://{stamp}.cloudapp.net:444/";
        }

        private static void RemoveConnectionHeaders(HttpHeaders headers)
        {
            // Per https://www.rfc-editor.org/rfc/rfc2616#section-14.10, remove incoming headers defined by Connection header as well as the Connection
            // header itself (hop-to-hop) before forwarding.  Header name starting with x-ms-* is microsoft internal headers and, if exists in Connection header,
            // it will not be removed (ref: MSRC 84957)
            var connection = headers is HttpRequestHeaders ? ((HttpRequestHeaders)headers).Connection : ((HttpResponseHeaders)headers).Connection;
            foreach (var name in connection.Where(n => !n.StartsWith("x-ms-", StringComparison.OrdinalIgnoreCase)))
            {
                headers.Remove(name);
            }
            headers.Remove("Connection");
            headers.Remove("Transfer-Encoding");
        }

        private static void DumpHeaders(StringBuilder strb, HttpHeaders headers)
        {
            if (headers != null)
            {
                foreach (var header in headers)
                {
                    strb.AppendLine(string.Format("{0}: {1}", header.Key, string.Join(", ", header.Value)));
                }
            }

            var connection = (headers as HttpRequestHeaders)?.Connection;
            strb.AppendLine(string.Format("Connection: {0}", connection == null ? "<NULL>" : string.Join(", ", connection)));
        }
    }
}