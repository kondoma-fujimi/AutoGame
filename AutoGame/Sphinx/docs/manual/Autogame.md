# ポケモンSV 自動孵化システム設計案

## 概要

ポケモンSVの孵化作業は単純なマクロではなく、ゲーム画面の状態に応じて処理内容を切り替える必要がある。

そのため、

- コマンド列を順番に実行する方式
- 単純なマクロ再生方式

ではなく、

**状態管理(StateMachine)を中心とした自動化システム**

として設計する。

---

# システム構成

```text
PC(C#)
├ Vision(OpenCV)
├ StateMachine
├ Workflow
├ GUI
└ UART通信

        ↓

Raspberry Pi Pico
├ HIDエミュレーション
└ コントローラー入力送信
```

## PC側の役割

PCは「頭脳」として動作する。

担当機能

- 画面認識
- 状態管理
- ワークフロー管理
- GUI設定画面
- UART通信

例

```text
現在どの画面か判定
↓
ピクニック中
↓
卵回収可能
↓
PicoにAボタン送信
```

---

## Pico側の役割

Picoは「入力装置」として動作する。

担当機能

- HID送信
- 押下処理
- スティック制御

例

```cpp
PressA();
PressB();
MoveStick();
ReleaseAll();
```

Picoには画面認識や状態管理を持たせない。

---

# 孵化フロー

## 実際の手順

### 1. 卵パワー取得

レストランで卵パワーを付与

```text
State:
GetEggPower
```

---

### 2. ピクニック開始

```text
State:
StartPicnic
```

---

### 3. 卵生成待機

卵パワーが有効な30分間待機

```text
State:
WaitEggGeneration
```

---

### 4. 手持ち整理

親ポケモンをボックスへ預ける

```text
State:
SetupParty
```

---

### 5. 孵化用手持ち作成

手持ち

- ほのおのからだ
- 卵5個

を準備

```text
State:
PrepareHatching
```

---

### 6. 孵化

卵が孵るまで移動

```text
State:
Hatching
```

---

### 7. 色違い判定

孵化後のポケモンを確認

```text
State:
CheckShiny
```

判定結果

```text
色違い
↓
通知
↓
停止

通常色
↓
逃がす
```

---

### 8. 次の卵補充

ボックスから次の卵を補充

```text
State:
RefillEgg
```

---

### 9. ボックス確認

```text
卵あり
↓
孵化へ戻る

卵なし
↓
卵回収工程へ戻る
```

---

# 状態遷移イメージ

```text
GetEggPower
    ↓
StartPicnic
    ↓
WaitEggGeneration
    ↓
SetupParty
    ↓
PrepareHatching
    ↓
Hatching
    ↓
CheckShiny
    ↓
RefillEgg
    ↓
┌─────────────┐
│ 卵が残っている？ │
└──────┬──────┘
       │YES
       ↓
    Hatching

       NO
       ↓
GetEggPower
```

---

# StateMachine設計案

```csharp
public enum GameState
{
    GetEggPower,
    StartPicnic,
    WaitEggGeneration,
    SetupParty,
    PrepareHatching,
    Hatching,
    CheckShiny,
    RefillEgg
}
```

メインループ

```csharp
while (true)
{
    switch(CurrentState)
    {
        case GameState.GetEggPower:
            break;

        case GameState.StartPicnic:
            break;

        case GameState.WaitEggGeneration:
            break;

        case GameState.SetupParty:
            break;

        case GameState.PrepareHatching:
            break;

        case GameState.Hatching:
            break;

        case GameState.CheckShiny:
            break;

        case GameState.RefillEgg:
            break;
    }
}
```

---

# Vision(OpenCV)

画面認識モジュール

```csharp
bool IsPicnicOpened();
bool IsBoxOpened();
bool HasEggInParty();
bool IsEggHatched();
bool IsShiny();
bool HasEggPower();
int GetEggCount();
```

役割

```text
画面を見る
↓
状態を判断する
↓
StateMachineへ通知する
```

---

# Controllerクラス

Pico通信専用

```csharp
class Controller
{
    void PressA();
    void PressB();
    void PressX();

    void MoveLeftStick(
        int x,
        int y);

    void Wait(int ms);
}
```

用途

```csharp
controller.PressA();
controller.Wait(300);
controller.PressB();
```

---

# Workflowクラス

機能ごとにワークフローを分離する

```text
Workflow
├ EggHatchWorkflow
├ RaidWorkflow
├ ItemFarmWorkflow
└ AutoBattleWorkflow
```

例

```csharp
EggHatchWorkflow
```

だけ実行する。

---

# 将来的な拡張案

状態をJSON化する。

例

```json
{
  "state":"Hatching",
  "transitions":[
    {
      "condition":"EggRemain",
      "next":"Hatching"
    },
    {
      "condition":"AllEggHatched",
      "next":"CheckShiny"
    }
  ]
}
```

メリット

- GUIで編集可能
- ソフト再ビルド不要
- 新機能追加が簡単

---

# 推奨アーキテクチャ

## 採用

```text
PC
├ OpenCV
├ StateMachine
├ Workflow
├ GUI
└ UART

Pico
└ HID入力送信
```

## 不採用

```text
Pico
├ 状態管理
├ 画面認識
├ 孵化ロジック
└ HID送信
```

理由

- 画面認識はPCが圧倒的に楽
- C#のデバッグが容易
- 機能追加しやすい
- 保守性が高い

---

# 結論

本システムは「マクロ実行機」ではなく、

**状態遷移(StateMachine)を中心としたゲーム自動化システム**

として設計する。

役割分担は

```text
PC = 頭脳
Pico = 手足
```

とすることで、

- 孵化
- レイド
- 金策
- 自動対戦

など様々な自動化処理へ発展させやすくなる。



まずは「動く骨組み」として、私ならこんな構成にします。

Plain Text
UI Thread
↓
Capture Thread
↓
Vision Thread
↓
StateMachine Thread
↓
Controller Thread

各スレッドは専用の責務だけ持ちます。

SharedGameState

まず全スレッドが参照する状態クラス

C#
public class SharedGameState
{
public volatile bool IsPicnicOpen;
public volatile bool IsBoxOpen;
public volatile bool IsShiny;
public volatile bool AllEggHatched;
 
public volatile int EggCount;
}

本格的に作るなら lock や ReaderWriterLockSlim を使いますが、まずはこれでOKです。

コマンド

Controllerへ送る命令です。

C#
public interface ICommand
{
void Execute(Controller controller);
}
C#
public class PressACommand : ICommand
{
public void Execute(Controller controller)
{
controller.PressA();
}
}
C#
public class OpenBoxCommand : ICommand
{
public void Execute(Controller controller)
{
controller.PressX();
controller.Wait(500);
}
}
Controller

UART送信クラス

C#
public class Controller
{
public void PressA()
{
Console.WriteLine("A");
// UART送信
}
 
public void PressX()
{
Console.WriteLine("X");
// UART送信
}
 
public void Wait(int ms)
{
Thread.Sleep(ms);
}
}
Capture Thread

映像取得のみ

C#
public class CaptureService
{
public Bitmap? LatestFrame;
 
public void Run()
{
while (true)
{
// キャプチャボードから取得
 
LatestFrame = CaptureFrame();
 
Thread.Sleep(16);
}
}
 
private Bitmap CaptureFrame()
{
return new Bitmap(1920,1080);
}
}
Vision Thread

画像解析のみ

C#
public class VisionService
{
private readonly CaptureService _capture;
private readonly SharedGameState _state;
 
public VisionService(
CaptureService capture,
SharedGameState state)
{
_capture = capture;
_state = state;
}
 
public void Run()
{
while(true)
{
var frame = _capture.LatestFrame;
 
if(frame == null)
{
Thread.Sleep(10);
continue;
}
 
Analyze(frame);
 
Thread.Sleep(50);
}
}
 
private void Analyze(Bitmap frame)
{
_state.IsPicnicOpen =
DetectPicnic(frame);
 
_state.EggCount =
DetectEggCount(frame);
 
_state.IsShiny =
DetectShiny(frame);
 
_state.AllEggHatched =
DetectAllEggHatched(frame);
}
 
bool DetectPicnic(Bitmap bmp) => false;
bool DetectShiny(Bitmap bmp) => false;
bool DetectAllEggHatched(Bitmap bmp) => false;
int DetectEggCount(Bitmap bmp) => 5;
}
StateMachine

頭脳

C#
public enum GameState
{
GetEggPower,
Picnic,
Hatching,
CheckShiny
}
C#
public class StateMachineService
{
private readonly SharedGameState _gameState;
 
private readonly BlockingCollection<ICommand>
_commandQueue;
 
public GameState CurrentState =
GameState.GetEggPower;
 
public StateMachineService(
SharedGameState gameState,
BlockingCollection<ICommand> commandQueue)
{
_gameState = gameState;
_commandQueue = commandQueue;
}
 
public void Run()
{
while(true)
{
switch(CurrentState)
{
case GameState.GetEggPower:
 
_commandQueue.Add(
new PressACommand());
 
CurrentState =
GameState.Picnic;
 
break;
 
case GameState.Picnic:
 
if(_gameState.EggCount >= 30)
{
CurrentState =
GameState.Hatching;
}
 
break;
 
case GameState.Hatching:
 
if(_gameState.AllEggHatched)
{
CurrentState =
GameState.CheckShiny;
}
 
break;
 
case GameState.CheckShiny:
 
if(_gameState.IsShiny)
{
Console.WriteLine(
"色違い発見");
}
 
CurrentState =
GameState.Picnic;
 
break;
}
 
Thread.Sleep(100);
}
}
}
Controller Thread

UART専用

C#
public class ControllerService
{
private readonly Controller _controller;
 
private readonly BlockingCollection<ICommand>
_queue;
 
public ControllerService(
Controller controller,
BlockingCollection<ICommand> queue)
{
_controller = controller;
_queue = queue;
}
 
public void Run()
{
while(true)
{
ICommand command =
_queue.Take();
 
command.Execute(_controller);
}
}
}
Program.cs

起動部分

C#
var gameState =
new SharedGameState();
 
var capture =
new CaptureService();
 
var commandQueue =
new BlockingCollection<ICommand>();
 
var controller =
new Controller();
 
var vision =
new VisionService(
capture,
gameState);
 
var stateMachine =
new StateMachineService(
gameState,
commandQueue);
 
var controllerService =
new ControllerService(
controller,
commandQueue);
 
new Thread(capture.Run).Start();
 
new Thread(vision.Run).Start();
 
new Thread(stateMachine.Run).Start();
 
new Thread(controllerService.Run).Start();
 
Console.ReadLine();

ただ、Masahiroさんのケースなら私はさらに一歩進めて、

Plain Text
CaptureThread
↓
FrameQueue
 
VisionThread
↓
ResultQueue
 
StateMachineThread
↓
CommandQueue
 
ControllerThread

という Queueベースのパイプライン構成 にします。

以前にやっていた OpenCV のマップ認識や、今後の色違い判定AIを考えると、こちらの方がフレーム落ちや処理詰まりに強くて拡張しやすいです。実運用を考えると、最終的にはこの構成がおすすめです。