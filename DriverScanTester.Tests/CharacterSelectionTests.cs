using DriverScanTester.Models;
using DriverScanTester.ViewModels;
using Xunit;

namespace DriverScanTester.Tests;

public class CharacterSelectionTests
{
    [Theory]
    [InlineData(PlayerClass.Knight, LoginCharacter.Archer, LoginCharacter.Knight)]
    [InlineData(PlayerClass.Archer, LoginCharacter.Knight, LoginCharacter.Archer)]
    [InlineData(PlayerClass.Spear, LoginCharacter.Mage, LoginCharacter.EmpSpear)]
    [InlineData(PlayerClass.Mage, LoginCharacter.Knight, LoginCharacter.Mage)]
    [InlineData(PlayerClass.Mage, LoginCharacter.MageAlli, LoginCharacter.MageAlli)]
    [InlineData(PlayerClass.Unknown, LoginCharacter.Archer, LoginCharacter.Archer)]
    public void SelectsMatchingCharacter(PlayerClass detected, LoginCharacter selected, LoginCharacter expected)
    {
        Assert.Equal(expected, MainViewModel.LoginForClass(detected, selected));
    }
}
