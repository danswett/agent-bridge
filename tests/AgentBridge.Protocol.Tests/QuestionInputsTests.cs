using AgentBridge.Protocol;
using Xunit;

// The InputShown test vectors in docs/protocol/v1-sessions.md: every client's helper must give these exact digests.
public class QuestionInputsTests
{
    [Theory]
    [InlineData("git push --force origin main", "d20c97f7d0825f2f93cb4052cd7e62799a2f731d5cecc35b5e6e21910362d940")]
    [InlineData("rm -rf ./caf\u00e9", "d965088457130f3543b16c2c4b5558399499ba6a1577ae4ca5d30afd0919d567")]
    [InlineData("rm -rf ./cafe\u0301", "cb8e8990ed5fd80898c0d79a0cf1c62d132dc1d61e1348cb8141f8711d0cc21d")]
    public void Shown_is_the_lower_case_hex_SHA_256_of_the_Input_UTF_8_as_sent_with_no_normalisation(string input, string digest) =>
        Assert.Equal(digest, QuestionInputs.Shown(input));
}
