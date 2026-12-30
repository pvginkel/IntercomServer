using System.Text;
using System.Text.Json.Nodes;
using IntercomServer.ChatGpt;
using IntercomServer.Tests.Harness;

namespace IntercomServer.Tests;

/// <summary>
/// The bridge's client of OpenAI's Live API starts a session with what Live fixes at its start:
/// the model, the voice model's instructions, one PCM rate for both directions, the voice, the
/// backend of Responses delegation with its model, its instructions and its tools. It starts with
/// no input, so the model does not speak first: she never greets, and the caller speaks first. An
/// intercom's 16 kHz microphone sets a 16 kHz session, so it goes in unresampled. OpenAI's events are read as the bridge acts on them: the backend's function
/// calls, its calls of the bridge's tool search, its web searches and the ends of its responses come
/// wrapped in a response event, as do the starts of its responses. A call is answered by its id, a
/// tool search with the tools it found, and the backend is then resumed. The close-out mutes the
/// microphone and hands the backend its prompt as a developer message. These pin the events' shapes
/// as OpenAI's reference and a session gave them; a session itself needs OpenAI, which the suite
/// does not cover. A send that has not returned within its limit is logged, with where it waits,
/// and again when it ends.
/// </summary>
public sealed class LiveSessionTests
{
    [Fact]
    public void A_session_starts_with_the_model_its_instructions_one_rate_the_voice_and_the_backend_and_no_input()
    {
        var start = LiveSession.StartMessage(
            new LiveSessionOptions(
                "gpt-live-1.1",
                "Antwoord in het Nederlands.",
                16000,
                "marin",
                "gpt-6-luna",
                "Voer de taken uit.",
                [new HostedWebSearch(), new FunctionTool("end_conversation", "Hang up.")]
            )
        );

        Assert.True(
            JsonNode.DeepEquals(
                JsonNode.Parse(
                    """
                    {
                      "type": "session.start",
                      "session": {
                        "model": "gpt-live-1.1",
                        "instructions": "Antwoord in het Nederlands.",
                        "audio": { "format": { "type": "audio/pcm", "rate": 16000 }, "output": { "voice": "marin" } },
                        "delegation": {
                          "type": "responses",
                          "responses": {
                            "model": "gpt-6-luna",
                            "instructions": "Voer de taken uit.",
                            "tools": [
                              { "type": "web_search" },
                              {
                                "type": "function",
                                "name": "end_conversation",
                                "description": "Hang up.",
                                "parameters": { "type": "object", "properties": {}, "additionalProperties": false }
                              }
                            ]
                          }
                        }
                      }
                    }
                    """
                ),
                start
            ),
            start.ToJsonString()
        );
    }

    [Theory]
    [InlineData("marin", "\"marin\"")]
    [InlineData("voice_123", """{ "id": "voice_123" }""")]
    public void A_voice_of_OpenAI_s_is_named_and_one_created_in_the_account_goes_by_its_id(string voice, string json)
    {
        var start = LiveSession.StartMessage(
            new LiveSessionOptions(
                "gpt-live-1.1",
                "Antwoord in het Nederlands.",
                16000,
                voice,
                "gpt-6-luna",
                "Voer de taken uit.",
                []
            )
        );

        var sent = start["session"]!["audio"]!["output"]!["voice"];
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), sent), sent!.ToJsonString());
    }

    [Theory]
    [InlineData(16000, 16000)]
    [InlineData(24000, 24000)]
    [InlineData(8000, 16000)]
    [InlineData(22050, 24000)]
    [InlineData(48000, 24000)]
    public void A_microphone_at_a_rate_Live_takes_sets_the_session_s_rate_and_any_other_goes_to_one_it_takes(
        int microphoneRate,
        int sessionRate
    )
    {
        Assert.Equal(sessionRate, LiveSession.RateFor(microphoneRate));
    }

    [Fact]
    public void OpenAI_s_events_are_read_as_the_bridge_acts_on_them()
    {
        Assert.Equal(
            new LiveStarted("live_1", "gpt-live-1.1"),
            Parse("""{"type":"session.started","session":{"id":"live_1","model":"gpt-live-1.1","status":"active"}}""")
        );
        Assert.Equal(
            [1, 2, 3, 4],
            Assert.IsType<LiveOutputAudio>(Parse("""{"type":"session.output_audio.delta","delta":"AQIDBA=="}""")).Pcm
        );
        Assert.Equal(
            new LiveInputTranscript(" Hallo", 6800, 7000),
            Parse("""{"event_id":"e","type":"session.input_transcript.delta","delta":" Hallo","start_ms":6800,"end_ms":7000}""")
        );
        Assert.Equal(
            new LiveOutputTranscript(" Hoi,", 1400, 1700),
            Parse("""{"event_id":"e","type":"session.output_transcript.delta","delta":" Hoi,","start_ms":1400,"end_ms":1700}""")
        );
        Assert.Equal(
            new LiveError("immutable_field_update", "The model cannot change."),
            Parse("""{"type":"error","error":{"type":"invalid_request_error","code":"immutable_field_update","message":"The model cannot change."}}""")
        );
        Assert.Equal(
            new LiveClosed("close_requested"),
            Parse("""{"type":"session.closed","reason":"close_requested","usage":{"seconds":14}}""")
        );
        Assert.Equal(
            "session.usage.updated",
            Assert.IsType<LiveOther>(Parse("""{"type":"session.usage.updated","usage":{"seconds":14}}""")).Type
        );
    }

    [Fact]
    public void The_backend_s_calls_its_searches_and_the_ends_of_its_responses_are_read_from_their_envelopes()
    {
        Assert.Equal(
            new LiveFunctionCall("call_D95p", "lights_turn_on_light", """{"room":"keuken"}"""),
            Parse(
                """{"type":"response.event","delegation_id":"item_1","event":{"type":"response.output_item.done","output_index":0,"item":{"id":"fc_1","type":"function_call","status":"completed","arguments":"{\"room\":\"keuken\"}","call_id":"call_D95p","name":"lights_turn_on_light"}}}"""
            )
        );
        Assert.Equal(
            new LiveToolSearch("call_ckVD", """{"servers":["lights"]}"""),
            Parse(
                """{"type":"response.event","delegation_id":"item_1","event":{"type":"response.output_item.done","item":{"id":"tsc_1","type":"tool_search_call","status":"completed","arguments":{"servers":["lights"]},"call_id":"call_ckVD","execution":"client"}}}"""
            )
        );
        Assert.Equal(
            new LiveWebSearch("Formula 1 latest news"),
            Parse(
                """{"type":"response.event","delegation_id":"item_1","event":{"type":"response.output_item.done","item":{"id":"ws_1","type":"web_search_call","status":"completed","action":{"type":"search","queries":["Formula 1 latest news"],"query":"Formula 1 latest news"}}}}"""
            )
        );
        Assert.Equal(
            new LiveResponseCreated(),
            Parse(
                """{"type":"response.event","delegation_id":"item_1","event":{"type":"response.created","response":{"id":"resp_1","status":"in_progress","model":"gpt-6-luna","previous_response_id":"resp_0","output":[]}}}"""
            )
        );
        Assert.Equal(
            new LiveResponseDone("completed", null),
            Parse(
                """{"type":"response.event","delegation_id":"item_1","event":{"type":"response.completed","response":{"id":"resp_1","status":"completed","error":null,"output":[]}}}"""
            )
        );
        Assert.Equal(
            new LiveResponseDone("failed", "The backend failed."),
            Parse(
                """{"type":"response.event","delegation_id":"item_1","event":{"type":"response.failed","response":{"id":"resp_1","status":"failed","error":{"code":"server_error","message":"The backend failed."},"output":[]}}}"""
            )
        );

        // A tool search OpenAI runs itself, a page the web search opens and the backend's answer
        // are OpenAI's to act on.
        Assert.Equal(
            "response.event",
            Assert.IsType<LiveOther>(
                Parse(
                    """{"type":"response.event","event":{"type":"response.output_item.done","item":{"id":"tsc_2","type":"tool_search_call","status":"completed","arguments":{"paths":["lights"]},"call_id":null,"execution":"server"}}}"""
                )
            ).Type
        );
        Assert.IsType<LiveOther>(
            Parse(
                """{"type":"response.event","event":{"type":"response.output_item.done","item":{"id":"ws_2","type":"web_search_call","status":"completed","action":{"type":"open_page","url":"https://example.com/"}}}}"""
            )
        );
        Assert.IsType<LiveOther>(
            Parse(
                """{"type":"response.event","event":{"type":"response.output_item.done","item":{"id":"msg_1","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"Het licht is aan."}]}}}"""
            )
        );
    }

    [Fact]
    public void A_web_search_whose_action_names_no_query_is_read_without_one()
    {
        Assert.Equal(
            new LiveWebSearch(null),
            Parse(
                """{"type":"response.event","delegation_id":"item_1","event":{"type":"response.output_item.done","item":{"id":"ws_1","type":"web_search_call","status":"completed","action":{"type":"search"}}}}"""
            )
        );
    }

    [Fact]
    public void A_call_is_answered_a_tool_search_with_the_tools_it_found_and_the_backend_resumed_as_Live_asks()
    {
        AssertJson(
            """
            {
              "type": "response.item.create",
              "item": { "type": "function_call_output", "call_id": "call_1", "output": "Saved memory 'thee.md'." }
            }
            """,
            LiveSession.FunctionOutputMessage("call_1", "Saved memory 'thee.md'.")
        );
        AssertJson(
            """
            {
              "type": "response.item.create",
              "item": {
                "type": "tool_search_output",
                "call_id": "call_2",
                "execution": "client",
                "tools": [
                  {
                    "type": "function",
                    "name": "lights_turn_on_light",
                    "description": "Turn on the light.",
                    "parameters": { "type": "object", "properties": {}, "additionalProperties": false }
                  }
                ]
              }
            }
            """,
            LiveSession.ToolSearchOutputMessage("call_2", [new FunctionTool("lights_turn_on_light", "Turn on the light.")])
        );
        AssertJson("""{ "type": "response.create" }""", LiveSession.ContinueMessage());
    }

    [Fact]
    public void The_close_out_mutes_the_microphone_and_hands_the_backend_its_prompt_as_a_developer_message()
    {
        AssertJson("""{ "type": "session.input_audio.mute" }""", LiveSession.MuteMessage());
        AssertJson(
            """
            {
              "type": "response.item.create",
              "item": {
                "type": "message",
                "role": "developer",
                "content": [{ "type": "input_text", "text": "Het gesprek is beëindigd." }]
              }
            }
            """,
            LiveSession.BackendMessage("Het gesprek is beëindigd.")
        );
    }

    [Fact]
    public async Task A_send_that_has_not_returned_in_time_is_logged_with_where_it_waits_and_again_when_it_ends()
    {
        using var log = ServerLog.Capture();
        var socket = new TaskCompletionSource();
        var sender = new LiveSender(
            "sess_1",
            (message, _) =>
                (string)message["type"]! == "session.input_audio.append" ? socket.Task : Task.CompletedTask,
            TimeSpan.FromMilliseconds(100)
        );
        var token = TestContext.Current.CancellationToken;

        // A send that returns at once logs nothing.
        await sender.SendAsync(LiveSession.MuteMessage(), token);

        var audio = sender.SendAsync(new JsonObject { ["type"] = "session.input_audio.append" }, token);
        var resume = sender.SendAsync(LiveSession.ContinueMessage(), token);
        await log.LoggedAsync<LiveSender>(
            "A session.input_audio.append send to Live session sess_1 has not returned after 0.1 s: it is in the socket"
        );
        await log.LoggedAsync<LiveSender>(
            "A response.create send to Live session sess_1 has not returned after 0.1 s: it is queued behind a session.input_audio.append send"
        );

        socket.SetResult();
        await audio;
        await resume;

        var messages = log.Messages<LiveSender>();
        Assert.Equal(4, messages.Count);
        Assert.Contains(
            messages,
            message => message.StartsWith("The session.input_audio.append send to Live session sess_1 ended after ")
        );
        Assert.Contains(
            messages,
            message => message.StartsWith("The response.create send to Live session sess_1 ended after ")
        );
    }

    private static void AssertJson(string expected, JsonObject actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), actual.ToJsonString());

    private static LiveEvent Parse(string json) => LiveSession.Parse(Encoding.UTF8.GetBytes(json));
}
