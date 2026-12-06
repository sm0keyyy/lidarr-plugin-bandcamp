using FluentValidation;
using NzbDrone.Core.Annotations;
using NzbDrone.Core.Download.Clients.Bandcamp;
using NzbDrone.Core.Validation;

namespace NzbDrone.Core.ImportLists.Bandcamp
{
    public class BandcampCollectionSettings : IImportListSettings
    {
        private static readonly InlineValidator<BandcampCollectionSettings> Validator = new()
        {
            v => v.RuleFor(c => c.Cookies).NotEmpty()
                .When(c => string.IsNullOrWhiteSpace(c.AuthConfiguration))
                .WithMessage("Session cookies are required when Shared Authentication is not configured")
        };

        // Lidarr requires a URL, but collection requests use the fixed Bandcamp account origin.
        string IImportListSettings.BaseUrl { get; set; } = BandcampApiClient.BandcampBaseUrl;

        [FieldDefinition(0, Label = "Session Cookies", Type = FieldType.Textbox, HelpText = "Paste the 'identity' cookie value from your browser's Bandcamp cookies.", Privacy = PrivacyLevel.Password)]
        public string Cookies { get; set; } = string.Empty;

        [FieldDefinition(1, Label = "Shared Authentication", Type = FieldType.Textbox, HelpText = "Exact name of a saved Bandcamp download client that owns authentication (its Shared Authentication must be empty). Leave empty to use Session Cookies instead.")]
        public string AuthConfiguration { get; set; } = string.Empty;

        public NzbDroneValidationResult Validate()
        {
            return new NzbDroneValidationResult(Validator.Validate(this));
        }
    }
}
