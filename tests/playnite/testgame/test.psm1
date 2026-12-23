# Used by CI only: adds a game to an empty Playnite and plays it, so the PocketHub add-on has something to report.
function OnApplicationStarted()
{
    $genre = $PlayniteApi.Database.Genres.Add("Test genre")
    $game = New-Object "Playnite.SDK.Models.Game" "Test Game"
    $game.IsInstalled = $true
    $game.InstallDirectory = "C:\testgame"
    $game.Playtime = 7200
    $game.GenreIds = New-Object "System.Collections.Generic.List[guid]"
    $game.GenreIds.Add($genre.Id)
    $play = New-Object "Playnite.SDK.Models.GameAction"
    $play.Type = "File"
    $play.Path = "C:\testgame\TestGame.exe"
    $play.IsPlayAction = $true
    $game.GameActions = New-Object "System.Collections.ObjectModel.ObservableCollection[Playnite.SDK.Models.GameAction]"
    $game.GameActions.Add($play)
    $PlayniteApi.Database.Games.Add($game)
    $PlayniteApi.StartGame($game.Id)
}
