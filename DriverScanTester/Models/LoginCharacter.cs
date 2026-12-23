namespace DriverScanTester.Models
{
    /// <summary>
    /// Character the automatic launcher login should log in with. The account and
    /// character selection point depend on this choice.
    /// </summary>
    public enum LoginCharacter
    {
        /// <summary>Knight account (default).</summary>
        Knight,

        /// <summary>Archer account.</summary>
        Archer,

        /// <summary>Mage account.</summary>
        Mage,

        /// <summary>Second Mage account.</summary>
        MageAlli,
        EmpSpear
    }

    public static class LoginCharacterExtensions
    {
        /// <summary>Display name used in the UI and in the startup log lines.</summary>
        public static string ToDisplayName(this LoginCharacter character) => character switch
        {
            LoginCharacter.Mage => "Mage",
            LoginCharacter.MageAlli => "mage_alli",
            LoginCharacter.EmpSpear => "EmpSpear",
            LoginCharacter.Archer => "Archer",
            _ => "Knight"
        };
    }
}
