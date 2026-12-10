/// Copy of `contract/secret-rules.json`, byte for byte; `SecretScannerTests` fails when they differ.
/// Source rather than a SwiftPM resource: `Bundle.module` looks for the resource bundle at the root
/// of the `.app`, where `build-app.sh` copies nothing and a signed app cannot hold extra files.
enum SecretScannerRules {
    static let json = #"""
{
  "version": 1,
  "replacement": "[SECRET]",
  "rules": [
    {"id": "private-key-block", "description": "PEM private key", "pattern": "-----BEGIN [A-Z ]*PRIVATE KEY-----"},
    {"id": "aws-access-key", "description": "AWS access key ID", "pattern": "\\b(?:AKIA|ASIA)[0-9A-Z]{16}\\b"},
    {"id": "github-token", "description": "GitHub token", "pattern": "\\b(?:gh[pousr]_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{60,})\\b"},
    {"id": "slack-token", "description": "Slack token", "pattern": "\\bxox[abprs]-[A-Za-z0-9-]{10,}\\b"},
    {"id": "google-api-key", "description": "Google API key", "pattern": "\\bAIza[0-9A-Za-z_-]{35}\\b"},
    {"id": "openai-key", "description": "OpenAI or Anthropic API key", "pattern": "\\bsk-(?:ant-|proj-)?[A-Za-z0-9_-]{20,}\\b"},
    {"id": "stripe-key", "description": "Stripe secret key", "pattern": "\\b(?:sk|rk)_live_[A-Za-z0-9]{20,}\\b"},
    {"id": "keboola-token", "description": "Keboola Storage API token", "pattern": "\\b\\d{1,8}-\\d{1,10}-[A-Za-z0-9]{40}\\b"},
    {"id": "jwt", "description": "JSON Web Token", "pattern": "\\beyJ[A-Za-z0-9_-]{10,}\\.eyJ[A-Za-z0-9_-]{10,}\\.[A-Za-z0-9_-]{10,}\\b"},
    {"id": "azure-account-key", "description": "Azure storage key in a connection string", "pattern": "(?i)AccountKey=[A-Za-z0-9+/=]{40,}"},
    {"id": "url-credentials", "description": "Credentials in a URL", "pattern": "(?i)\\b[a-z][a-z0-9+.-]*://[^\\s/:@]+:[^\\s/@]+@"},
    {"id": "secret-assignment", "description": "password, secret or token assigned a value", "pattern": "(?i)\\b(?:password|passwd|pwd|heslo|secret|api[_-]?key|access[_-]?token|auth[_-]?token|client[_-]?secret)\\s*[:=]\\s*\\S{6,}"}
  ],
  "entropy": {"minLength": 20, "base64MinBitsPerChar": 4.5, "hexMinBitsPerChar": 3.0, "ignoreGuid": true},
  "passwordLike": {"minLength": 10, "maxLength": 64, "requireClasses": ["lower", "upper", "digit", "symbol"], "appliesTo": ["typedText"]}
}

"""#
}
