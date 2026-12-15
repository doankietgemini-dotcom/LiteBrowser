; LiteBrowser Windows Installer Script (Inno Setup 6)
; Automatically checks & installs .NET 10 Desktop Runtime if missing on target PC

#define MyAppName "LiteBrowser"
#define MyAppVersion "1.1.0"
#define MyAppPublisher "LiteBrowser Personal"
#define MyAppExeName "LiteBrowser.exe"

[Setup]
AppId={{B7F4E29A-6D81-4C2E-9F51-82A1C7E034B9}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={code:GetDefaultInstallDir}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
DisableWelcomePage=no
DisableDirPage=no
OutputDir=D:\03_Du-An\LiteBrowser\Installer
OutputBaseFilename=LiteBrowser_Setup
SetupIconFile=D:\03_Du-An\LiteBrowser\src\Assets\app.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
WizardStyle=modern
WizardImageFile=D:\03_Du-An\LiteBrowser\Installer\setup_cover.bmp
WizardSmallImageFile=D:\03_Du-An\LiteBrowser\Installer\setup_small.bmp
WizardImageStretch=yes
Compression=lzma2/ultra64
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
CloseApplications=yes
RestartApplications=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Messages]
WelcomeLabel1=ChÃ o má»«ng cÃ i Ä‘áº·t [name]
WelcomeLabel2=TrÃ¬nh hÆ°á»›ng dáº«n nÃ y sáº½ cÃ i Ä‘áº·t [name/ver] lÃªn mÃ¡y tÃ­nh cá»§a báº¡n.%n%nâ€¢ Nháº¹ RAM, giao diá»‡n hiá»‡n Ä‘áº¡i (SÃ¡ng/Tá»‘i/Theo Windows)%nâ€¢ Äa tÃ i khoáº£n giá»‘ng Chrome, Cháº·n quáº£ng cÃ¡o, Táº£i Video, Äá»c sáº¡ch, Xuáº¥t PDF%n%nBáº¡n cÃ³ thá»ƒ tá»± chá»n á»• Ä‘Ä©a (C:, D:, E:...) á»Ÿ bÆ°á»›c tiáº¿p theo!
SelectDirLabel3=Chá»n thÆ° má»¥c vÃ  á»• Ä‘Ä©a báº¡n muá»‘n cÃ i Ä‘áº·t [name]:
SelectDirBrowseLabel=Äá»ƒ tiáº¿p tá»¥c, báº¥m Next. Náº¿u muá»‘n chá»n á»• Ä‘Ä©a khÃ¡c (VD: á»• D:\LiteBrowser), báº¥m Browse...
SelectTasksDesc=Chá»n thÃªm cÃ¡c tÃ¹y chá»n tiá»‡n Ã­ch:
ReadyLabel1=ÄÃ£ sáºµn sÃ ng cÃ i Ä‘áº·t [name] lÃªn mÃ¡y tÃ­nh cá»§a báº¡n.
FinishedHeadingLabel=CÃ i Ä‘áº·t [name] hoÃ n táº¥t!
FinishedLabelNoIcons=ÄÃ£ cÃ i Ä‘áº·t xong [name]. Báº¡n cÃ³ thá»ƒ má»Ÿ trÃ¬nh duyá»‡t lÃªn dÃ¹ng ngay bÃ¢y giá».
FinishedLabel=ÄÃ£ cÃ i Ä‘áº·t xong [name]. Báº¥m Finish Ä‘á»ƒ hoÃ n táº¥t vÃ  tráº£i nghiá»‡m ngay!

[Tasks]
Name: "desktopicon"; Description: "Táº¡o biá»ƒu tÆ°á»£ng LiteBrowser ngoÃ i mÃ n hÃ¬nh Desktop"; GroupDescription: "Biá»ƒu tÆ°á»£ng nhanh:"

[Files]
Source: "D:\03_Du-An\LiteBrowser\App\LiteBrowser.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "D:\03_Du-An\LiteBrowser\README.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\Gá»¡ cÃ i Ä‘áº·t {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Má»Ÿ {#MyAppName} ngay bÃ¢y giá»"; Flags: nowait postinstall

[Code]
var
  DownloadPage: TDownloadWizardPage;
  NeedDotNet10: Boolean;

function GetDefaultInstallDir(Param: String): String;
begin
  if DirExists('D:\') then
    Result := 'D:\LiteBrowser'
  else
    Result := ExpandConstant('{localappdata}\Programs\LiteBrowser');
end;

function IsDotNet10DesktopInstalled(): Boolean;
var
  Names: TArrayOfString;
  FindRec: TFindRec;
  I: Integer;
begin
  Result := False;
  if RegGetValueNames(HKLM64, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App', Names) then
  begin
    for I := 0 to GetArrayLength(Names) - 1 do
    begin
      if Pos('10.', Names[I]) = 1 then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;
  if DirExists(ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App')) then
  begin
    if FindFirst(ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App\10.*'), FindRec) then
    begin
      FindClose(FindRec);
      Result := True;
    end;
  end;
end;

function OnDownloadProgress(const Url, FileName: String; const Progress, ProgressMax: Int64): Boolean;
begin
  if ProgressMax <> 0 then
    Log(Format('Downloading %s: %d%%', [FileName, (Progress * 100) div ProgressMax]));
  Result := True;
end;

procedure InitializeWizard;
begin
  NeedDotNet10 := not IsDotNet10DesktopInstalled();
  DownloadPage := CreateDownloadPage(
    'Äang táº£i thÃ nh pháº§n há»‡ thá»‘ng (.NET 10 Desktop Runtime)',
    'MÃ¡y báº¡n chÆ°a cÃ³ .NET 10 Runtime â€” trÃ¬nh cÃ i Ä‘áº·t Ä‘ang tá»± táº£i báº£n chÃ­nh chá»§ Microsoft...',
    @OnDownloadProgress
  );
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  ResultCode: Integer;
  DotNetInstaller: String;
begin
  Result := True;
  if (CurPageID = wpReady) and NeedDotNet10 then
  begin
    DownloadPage.Clear;
    DownloadPage.Add('https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe', 'windowsdesktop-runtime-10-win-x64.exe', '');
    DownloadPage.Show;
    try
      try
        DownloadPage.Download;
        DotNetInstaller := ExpandConstant('{tmp}\windowsdesktop-runtime-10-win-x64.exe');
        DownloadPage.SetText('Äang tá»± Ä‘á»™ng cÃ i Ä‘áº·t .NET 10 Desktop Runtime...', 'Vui lÃ²ng chá» khoáº£ng 15-30 giÃ¢y...');
        if Exec(DotNetInstaller, '/install /quiet /norestart', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
        begin
          NeedDotNet10 := False;
        end
        else
        begin
          MsgBox('KhÃ´ng thá»ƒ tá»± cÃ i .NET 10 Runtime (mÃ£ lá»—i ' + IntToStr(ResultCode) + '). Báº¡n cÃ³ thá»ƒ táº£i thá»§ cÃ´ng tá»« Microsoft.', mbError, MB_OK);
        end;
      except
        if DownloadPage.AbortedByUser then
        begin
          Result := False;
        end
        else
        begin
          MsgBox('KhÃ´ng táº£i Ä‘Æ°á»£c .NET 10 Runtime (kiá»ƒm tra káº¿t ná»‘i máº¡ng): ' + GetExceptionMessage, mbError, MB_OK);
          Result := False;
        end;
      end;
    finally
      DownloadPage.Hide;
    end;
  end;
end;
