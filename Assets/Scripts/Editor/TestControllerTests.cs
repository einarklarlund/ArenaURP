using NUnit.Framework;
using UnityEngine;

public class TestControllerTests
{
    [SetUp]
    public void SetUp()
    {
        TestController.Clear();
    }

    [TearDown]
    public void TearDown()
    {
        TestController.Clear();
    }

    [Test]
    public void ExecuteCommand_ParsesLookMoveAttackAndClear()
    {
        Assert.IsTrue(TestController.ExecuteCommand("look 180 -80"));
        Assert.IsTrue(TestController.InputActive);
        Assert.IsTrue(TestController.HasLook);
        Assert.AreEqual(180f, TestController.LookYaw);
        Assert.AreEqual(-80f, TestController.LookPitch);

        Assert.IsTrue(TestController.ExecuteCommand("move 0 1"));
        Assert.AreEqual(new Vector2(0f, 1f), TestController.Move);

        Assert.IsTrue(TestController.ExecuteCommand("attack 1"));
        TestController.StepFrame();
        Assert.IsTrue(TestController.AttackHeld);
        Assert.IsTrue(TestController.AttackPressedThisFrame);
        Assert.IsFalse(TestController.AttackReleasedThisFrame);

        TestController.StepFrame();
        Assert.IsTrue(TestController.AttackHeld);
        Assert.IsFalse(TestController.AttackPressedThisFrame);

        Assert.IsTrue(TestController.ExecuteCommand("attack 0"));
        TestController.StepFrame();
        Assert.IsFalse(TestController.AttackHeld);
        Assert.IsTrue(TestController.AttackReleasedThisFrame);

        Assert.IsTrue(TestController.ExecuteCommand("jump 1"));
        TestController.StepFrame();
        Assert.IsTrue(TestController.JumpHeld);
        Assert.IsTrue(TestController.JumpPressedThisFrame);

        TestController.StepFrame();
        Assert.IsTrue(TestController.JumpHeld);
        Assert.IsFalse(TestController.JumpPressedThisFrame);

        Assert.IsTrue(TestController.ExecuteCommand("jump 0"));
        TestController.StepFrame();
        Assert.IsFalse(TestController.JumpHeld);
        Assert.IsFalse(TestController.JumpPressedThisFrame);

        Assert.IsTrue(TestController.ExecuteCommand("clear"));
        Assert.IsFalse(TestController.InputActive);
        Assert.IsFalse(TestController.HasLook);
        Assert.AreEqual(Vector2.zero, TestController.Move);
        Assert.IsFalse(TestController.JumpHeld);
    }

    [Test]
    public void ExecuteCommand_ClampsPitchAndMoveAndRejectsInvalidCommands()
    {
        Assert.IsTrue(TestController.ExecuteCommand("look 45 -150"));
        Assert.AreEqual(-90f, TestController.LookPitch);

        Assert.IsTrue(TestController.ExecuteCommand("move 5 -5"));
        Assert.AreEqual(new Vector2(1f, -1f), TestController.Move);

        Assert.IsFalse(TestController.ExecuteCommand("unknown_cmd"));
        Assert.IsFalse(TestController.ExecuteCommand("look notanumber 0"));
        Assert.IsFalse(TestController.ExecuteCommand(""));
    }
}
