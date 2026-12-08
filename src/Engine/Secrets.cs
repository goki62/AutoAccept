using System;
using System.Text.RegularExpressions;

namespace AutoAccept
{
    /// <summary>Hides passwords, tokens and keys before prompt text is written anywhere (history.log, the History
    /// window, notifications, the scan report). The command filter still sees the full text.
    /// Public only so test\run-redact-test.ps1 can load this file on its own with Add-Type.</summary>
    public static class Secrets
    {
        public const string Mark = "[hidden]";

        const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

        // A quoted string, or everything up to a space / quote / separator.
        const string Value = @"(?:""[^""]*""|'[^']*'|[^\s""';&|,)]+)";

        // Names of things that hold a secret: API_KEY, GITHUB_TOKEN, db.password, client-secret, AccountKey ...
        const string Name =
            @"[A-Za-z0-9_.\-]*(?:passw(?:or)?d|pwd|passphrase|secret|token|api[_\-]?key|apikey|access[_\-]?key|" +
            @"private[_\-]?key|account[_\-]?key|shared[_\-]?access[_\-]?(?:key|signature)|credentials?)[A-Za-z0-9_]*";

        struct Rule
        {
            public Regex Re;
            public string With;
            public Rule(string pattern, string with) { Re = new Regex(pattern, Opt); With = with; }
        }

        static readonly Rule[] Rules =
        {
            // Private key blocks.
            new Rule(@"-----BEGIN [A-Z ]*PRIVATE KEY-----.*?(?:-----END [A-Z ]*PRIVATE KEY-----|$)", Mark),

            // Tokens recognisable by their prefix.
            new Rule(@"\b(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,})", Mark),                  // GitHub
            new Rule(@"\bsk-(?:ant-|proj-|live-|test-)?[A-Za-z0-9_\-]{16,}", Mark),                              // OpenAI, Anthropic
            new Rule(@"\b[sr]k_(?:live|test)_[A-Za-z0-9]{16,}", Mark),                                           // Stripe
            new Rule(@"\bxox[abprs]-[A-Za-z0-9\-]{10,}", Mark),                                                  // Slack
            new Rule(@"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b", Mark),                                                    // AWS access key id
            new Rule(@"\bAIza[0-9A-Za-z_\-]{35}", Mark),                                                         // Google API key
            new Rule(@"\bglpat-[A-Za-z0-9_\-]{20,}", Mark),                                                      // GitLab
            new Rule(@"\bnpm_[A-Za-z0-9]{36}\b", Mark),                                                          // npm
            new Rule(@"\bhf_[A-Za-z0-9]{30,}", Mark),                                                            // Hugging Face
            new Rule(@"\bpypi-[A-Za-z0-9_\-]{50,}", Mark),                                                       // PyPI
            new Rule(@"\beyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}", Mark),               // JWT

            // Authorization: Bearer xyz / Basic xyz / token xyz (the scheme goes too).
            new Rule(@"(Authorization[""']?\s*[:=]\s*)(?:(?:Bearer|Basic|Token|Digest|Bot|Negotiate)\s+)?[^\s""',;]+", "$1" + Mark),
            new Rule(@"(\bBearer\s+)[A-Za-z0-9\-._~+/]{8,}=*", "$1" + Mark),

            // https://user:password@host
            new Rule(@"(\b[a-z][a-z0-9+.\-]*://[^/\s:@]+:)[^/\s@]+@", "$1" + Mark + "@"),

            // ?access_token=... &sig=...
            new Rule(@"([?&](?:access_token|token|api_key|apikey|key|sig|signature|code|password|secret|client_secret)=)[^&\s""'#]+", "$1" + Mark),

            // curl -u user:password
            new Rule(@"((?:^|\s)(?:-u|--user)\s+[""']?[^\s:""']+:)[^\s""']+", "$1" + Mark),

            // ConvertTo-SecureString "plain text" -AsPlainText
            new Rule(@"(ConvertTo-SecureString\s+(?:-String\s+)?)" + Value, "$1" + Mark),

            // --password xyz, -Token xyz, --api-key xyz (a value after a space)
            new Rule(@"((?<![A-Za-z0-9_])--?(?:passw(?:or)?d|pwd|passphrase|token|secret|api-?key|access-?key|access-?token|" +
                     @"auth-?token|client-?secret|pat|personal-?access-?token|account-?key|sas-?token)(?![\w\-])\s+)(?!-)" + Value,
                     "$1" + Mark),

            // NAME=value, NAME: value, "name":"value", $env:API_KEY = "value", --password=value.
            // After a colon there must be a space or a quote, so https://user-token:xyz@host is left to the URL rule.
            new Rule(@"((?<![A-Za-z0-9_])" + Name + @"(?:[""']?\s*=\s*|[""']?\s*:(?=[\s""'])\s*))" + Value, "$1" + Mark),
        };

        /// <summary>The text with every secret it recognises replaced by [hidden]. Never throws.</summary>
        public static string Hide(string text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            string s = text;
            foreach (Rule r in Rules)
            {
                try { s = r.Re.Replace(s, r.With); }
                catch (RegexMatchTimeoutException) { }
            }
            return s;
        }
    }
}
