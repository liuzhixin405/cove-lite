//! Client tests against a local fake HTTP server, plus one ignored live test.

use std::sync::Arc;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::time::{Duration, Instant};

use serde_json::{Value, json};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use tokio::sync::Mutex;

use crate::*;

#[derive(Clone)]
enum Reply {
    Status(u16, String),
    /// SSE chunks, each written after its delay; then the connection closes.
    Sse(Vec<(Duration, String)>),
    /// Headers and one chunk, then a chunk every 20 ms until the client hangs up.
    Endless(String),
    Json(Value),
}

struct Fake {
    url: String,
    hits: Arc<AtomicUsize>,
    bodies: Arc<Mutex<Vec<(String, Value)>>>,
    hung_up: Arc<AtomicBool>,
}

/// Serves `replies[i]` to the i-th request; the last one repeats.
async fn serve(replies: Vec<Reply>) -> Fake {
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let url = format!("http://{}", listener.local_addr().unwrap());
    let hits = Arc::new(AtomicUsize::new(0));
    let bodies = Arc::new(Mutex::new(Vec::new()));
    let hung_up = Arc::new(AtomicBool::new(false));
    let (h, b, d) = (hits.clone(), bodies.clone(), hung_up.clone());
    tokio::spawn(async move {
        loop {
            let Ok((socket, _)) = listener.accept().await else {
                return;
            };
            let n = h.fetch_add(1, Ordering::SeqCst);
            let reply = replies[n.min(replies.len() - 1)].clone();
            let (b, d) = (b.clone(), d.clone());
            tokio::spawn(handle(socket, reply, b, d));
        }
    });
    Fake {
        url,
        hits,
        bodies,
        hung_up,
    }
}

async fn handle(
    mut socket: TcpStream,
    reply: Reply,
    bodies: Arc<Mutex<Vec<(String, Value)>>>,
    hung_up: Arc<AtomicBool>,
) {
    let mut buf = Vec::new();
    let mut tmp = [0u8; 4096];
    let header_end = loop {
        let n = socket.read(&mut tmp).await.unwrap_or(0);
        if n == 0 {
            return;
        }
        buf.extend_from_slice(&tmp[..n]);
        if let Some(i) = buf.windows(4).position(|w| w == b"\r\n\r\n") {
            break i + 4;
        }
    };
    let head = String::from_utf8_lossy(&buf[..header_end]).to_string();
    let length = head
        .lines()
        .find_map(|l| {
            let (k, v) = l.split_once(':')?;
            k.eq_ignore_ascii_case("content-length")
                .then(|| v.trim().parse::<usize>().ok())?
        })
        .unwrap_or(0);
    while buf.len() < header_end + length {
        let n = socket.read(&mut tmp).await.unwrap_or(0);
        if n == 0 {
            break;
        }
        buf.extend_from_slice(&tmp[..n]);
    }
    let path = head.split_whitespace().nth(1).unwrap_or("").to_owned();
    let body = serde_json::from_slice(&buf[header_end..]).unwrap_or(Value::Null);
    bodies.lock().await.push((path, body));
    let sse_head = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n";
    match reply {
        Reply::Status(status, body) => {
            let text = format!(
                "HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                body.len()
            );
            let _ = socket.write_all(text.as_bytes()).await;
        }
        Reply::Json(value) => {
            let body = value.to_string();
            let text = format!(
                "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                body.len()
            );
            let _ = socket.write_all(text.as_bytes()).await;
        }
        Reply::Sse(chunks) => {
            let _ = socket.write_all(sse_head.as_bytes()).await;
            for (delay, chunk) in chunks {
                tokio::time::sleep(delay).await;
                if socket.write_all(chunk.as_bytes()).await.is_err() {
                    return;
                }
                let _ = socket.flush().await;
            }
        }
        Reply::Endless(first) => {
            let _ = socket.write_all(sse_head.as_bytes()).await;
            let _ = socket.write_all(first.as_bytes()).await;
            let filler = data(r#"{"choices":[{"index":0,"delta":{"content":" "}}]}"#);
            for _ in 0..500 {
                tokio::time::sleep(Duration::from_millis(20)).await;
                if socket.write_all(filler.as_bytes()).await.is_err() {
                    hung_up.store(true, Ordering::SeqCst);
                    return;
                }
            }
        }
    }
    let _ = socket.shutdown().await;
}

fn data(json: &str) -> String {
    format!("data: {json}\n\n")
}

fn content(text: &str) -> String {
    data(&json!({"choices":[{"index":0,"delta":{"content":text},"finish_reason":null}]}).to_string())
}

fn finish(reason: &str) -> String {
    data(&format!(
        r#"{{"choices":[{{"index":0,"delta":{{}},"finish_reason":"{reason}"}}],"timings":{{"cache_n":7,"prompt_n":13,"prompt_ms":10.0,"prompt_per_second":1300.0,"predicted_n":5,"predicted_ms":20.0,"predicted_per_second":250.0}}}}"#
    ))
}

fn usage_frame() -> String {
    data(r#"{"choices":[],"usage":{"prompt_tokens":20,"completion_tokens":5,"total_tokens":25}}"#)
}

fn ok_stream(answer: &str) -> Reply {
    Reply::Sse(
        [content(answer), finish("stop"), usage_frame(), data("[DONE]")]
            .into_iter()
            .map(|c| (Duration::ZERO, c))
            .collect(),
    )
}

fn client(url: &str) -> Client {
    let mut config = ClientConfig::new(format!("{url}/v1/"));
    config.retry = RetryPolicy {
        delays: vec![Duration::from_millis(10); 3],
    };
    config.timeouts.first_token = Duration::from_secs(5);
    config.timeouts.stall = Duration::from_secs(5);
    Client::new(config).unwrap()
}

fn msgs() -> Vec<Message> {
    vec![Message::system("s"), Message::user("u")]
}

fn schema_opts() -> CallOptions {
    CallOptions::new(256, OutputMode::Schema)
}

#[tokio::test]
async fn streams_action_with_reasoning_usage_and_timings() {
    let fake = serve(vec![Reply::Sse(vec![
        (Duration::ZERO, data(r#"{"choices":[{"index":0,"delta":{"role":"assistant","content":null}}]}"#)),
        (Duration::ZERO, data(r#"{"choices":[{"index":0,"delta":{"reasoning_content":"hmm"}}]}"#)),
        (Duration::from_millis(30), content("{\"action\":\"read\",")),
        (Duration::ZERO, content("\"path\":\"src/a.rs\",\"start\":4}")),
        (Duration::ZERO, finish("stop")),
        (Duration::ZERO, usage_frame()),
        (Duration::ZERO, data("[DONE]")),
    ])])
    .await;
    let (tx, mut rx) = tokio::sync::mpsc::unbounded_channel();
    let mut opts = schema_opts();
    opts.estimated_input_tokens = Some(22);
    opts.thinking = Some(false);
    opts.id_slot = Some(0);
    opts.progress = Some(tx);
    let reply = client(&fake.url)
        .call(&msgs(), &LOCATE_ACTIONS, &opts, &CancellationToken::new())
        .await
        .unwrap();
    assert_eq!(reply.action.action, "read");
    assert_eq!(reply.action.params["start"], 4);
    assert_eq!(reply.finish_reason.as_deref(), Some("stop"));
    assert_eq!(reply.reasoning.source, ReasoningSource::Field);
    assert_eq!(reply.reasoning.chars, 3);
    assert!(reply.reasoning.duration_ms >= 20);
    let u = &reply.usage;
    assert_eq!(u.estimated_input_tokens, Some(22));
    assert_eq!(u.reported_input_tokens, Some(20));
    assert_eq!(u.output_tokens, Some(5));
    assert!(u.server_reported);
    assert_eq!(u.attempts, 1);
    assert_eq!(reply.timings.as_ref().unwrap().cache_n, Some(7));
    assert!(!reply.text.contains("hmm"));
    let mut seen = Vec::new();
    while let Ok(p) = rx.try_recv() {
        seen.push(p);
    }
    assert_eq!(seen[0], Progress::Reasoning("hmm".into()));
    // Request body (0006 §5).
    let bodies = fake.bodies.lock().await;
    let (path, body) = &bodies[0];
    assert_eq!(path, "/v1/chat/completions");
    assert_eq!(body["stream"], true);
    assert_eq!(body["stream_options"]["include_usage"], true);
    assert_eq!(body["max_tokens"], 256);
    assert!((body["temperature"].as_f64().unwrap() - 0.2).abs() < 1e-6);
    assert_eq!(body["cache_prompt"], true);
    assert_eq!(body["id_slot"], 0);
    assert_eq!(body["chat_template_kwargs"], json!({"enable_thinking": false}));
    assert_eq!(body["response_format"]["type"], "json_schema");
    assert_eq!(body["response_format"]["json_schema"]["name"], "locate_action");
    assert_eq!(
        body["response_format"]["json_schema"]["schema"]["required"],
        json!(["action"])
    );
}

#[test]
fn request_body_schema_mode_and_required_action() {
    let mut config = ClientConfig::new("http://127.0.0.1:1");
    config.schema_mode = SchemaMode::OneOf;
    let client = Client::new(config).unwrap();
    let mut opts = schema_opts();
    let schema = |body: Value| body["response_format"]["json_schema"]["schema"].clone();
    let body = client.request_body(&msgs(), &EXECUTE_ACTIONS, &opts);
    assert_eq!(schema(body)["oneOf"].as_array().unwrap().len(), 9);
    opts.schema_mode = Some(SchemaMode::Flat);
    let body = client.request_body(&msgs(), &EXECUTE_ACTIONS, &opts);
    assert_eq!(schema(body)["required"], json!(["action"]));
    opts.require_action = Some("write".into());
    let body = client.request_body(&msgs(), &EXECUTE_ACTIONS, &opts);
    let s = schema(body);
    assert_eq!(s["properties"]["action"]["const"], "write");
    assert_eq!(s["required"], json!(["action", "path", "content"]));
}

#[tokio::test]
async fn think_tags_in_content_are_not_the_answer() {
    let fake = serve(vec![ok_stream("<think>a {plan}</think>\n{\"action\":\"done\",\"files\":[\"a\"]}")]).await;
    let reply = client(&fake.url)
        .call(&msgs(), &LOCATE_ACTIONS, &schema_opts(), &CancellationToken::new())
        .await
        .unwrap();
    assert_eq!(reply.action.action, "done");
    assert_eq!(reply.reasoning.source, ReasoningSource::Tags);
    assert_eq!(reply.reasoning.chars, "a {plan}".len());
}

#[tokio::test]
async fn text_modes_and_no_response_format() {
    let hybrid = "{\"action\":\"write\",\"path\":\"a.txt\"}\n```\nhi \"x\"\n```";
    let fake = serve(vec![ok_stream(hybrid)]).await;
    let mut opts = CallOptions::new(64, OutputMode::Text(TextFormat::Hybrid));
    opts.extra.insert("top_k".into(), json!(1));
    let reply = client(&fake.url)
        .call(&msgs(), &EXECUTE_ACTIONS, &opts, &CancellationToken::new())
        .await
        .unwrap();
    assert_eq!(reply.action.str("content"), Some("hi \"x\"\n"));
    let bodies = fake.bodies.lock().await;
    assert!(bodies[0].1.get("response_format").is_none());
    assert!(bodies[0].1.get("chat_template_kwargs").is_none());
    assert_eq!(bodies[0].1["top_k"], 1);
}

#[tokio::test]
async fn retries_5xx_on_schedule_then_succeeds() {
    let busy = Reply::Status(503, r#"{"error":{"code":503,"message":"Loading model"}}"#.into());
    let fake = serve(vec![
        busy.clone(),
        busy.clone(),
        busy,
        ok_stream(r#"{"action":"note","text":"t"}"#),
    ])
    .await;
    let mut config = ClientConfig::new(&fake.url);
    config.retry = RetryPolicy {
        delays: vec![
            Duration::from_millis(30),
            Duration::from_millis(60),
            Duration::from_millis(120),
        ],
    };
    let (tx, mut rx) = tokio::sync::mpsc::unbounded_channel();
    let mut opts = schema_opts();
    opts.progress = Some(tx);
    let started = Instant::now();
    let reply = Client::new(config)
        .unwrap()
        .call(&msgs(), &LOCATE_ACTIONS, &opts, &CancellationToken::new())
        .await
        .unwrap();
    assert!(started.elapsed() >= Duration::from_millis(210));
    assert_eq!(reply.usage.attempts, 4);
    assert_eq!(fake.hits.load(Ordering::SeqCst), 4);
    let delays: Vec<Duration> = std::iter::from_fn(|| rx.try_recv().ok())
        .filter_map(|p| match p {
            Progress::Retrying { delay, .. } => Some(delay),
            _ => None,
        })
        .collect();
    assert_eq!(delays.len(), 3);
    assert_eq!(delays[2], Duration::from_millis(120));
}

#[tokio::test]
async fn a_grammar_exception_from_the_server_is_answered_without_decoding_constraints() {
    // The same prompt made llama.cpp's grammar sampler throw on every retry (final eval, twice):
    // the task was lost. Asked once without `response_format`, the model still answers in JSON.
    let broken = Reply::Status(
        500,
        r#"{"error":{"code":500,"message":"got exception: Unexpected empty grammar stack after accepting piece: / (14)"}}"#.into(),
    );
    let fake = serve(vec![
        broken.clone(),
        broken.clone(),
        broken.clone(),
        broken,
        ok_stream("```json\n{\"action\":\"note\",\"text\":\"t\"}\n```"),
    ])
    .await;
    let reply = client(&fake.url)
        .call(&msgs(), &LOCATE_ACTIONS, &schema_opts(), &CancellationToken::new())
        .await
        .unwrap();
    assert_eq!(reply.action.action, "note");
    let bodies = fake.bodies.lock().await;
    assert_eq!(bodies.len(), 5);
    assert!(bodies[3].1.get("response_format").is_some());
    assert!(bodies[4].1.get("response_format").is_none());
}

#[tokio::test]
async fn a_5xx_retry_samples_with_a_new_seed() {
    // llama.cpp answered 500 "Unexpected empty grammar stack" for one particular sampled
    // sequence (the final eval lost a whole task to it): the same seed would repeat it.
    let broken = Reply::Status(
        500,
        r#"{"error":{"code":500,"message":"got exception: Unexpected empty grammar stack after accepting piece: / (14)"}}"#.into(),
    );
    let fake = serve(vec![broken.clone(), broken, ok_stream(r#"{"action":"note","text":"t"}"#)]).await;
    let mut config = ClientConfig::new(&fake.url);
    config.retry = RetryPolicy { delays: vec![Duration::from_millis(10); 3] };
    let mut opts = schema_opts();
    opts.extra.insert("seed".into(), json!(1));
    let reply = Client::new(config)
        .unwrap()
        .call(&msgs(), &LOCATE_ACTIONS, &opts, &CancellationToken::new())
        .await
        .unwrap();
    assert_eq!(reply.usage.attempts, 3);
    let bodies = fake.bodies.lock().await;
    let seeds: Vec<i64> = bodies.iter().map(|(_, b)| b["seed"].as_i64().unwrap()).collect();
    assert_eq!(seeds, [1, 2, 3]);
}

#[tokio::test]
async fn gives_up_after_three_retries() {
    let fake = serve(vec![Reply::Status(500, "boom".into())]).await;
    let err = client(&fake.url)
        .call(&msgs(), &LOCATE_ACTIONS, &schema_opts(), &CancellationToken::new())
        .await
        .unwrap_err();
    assert!(matches!(err, ModelError::Http { status: 500, .. }));
    assert_eq!(fake.hits.load(Ordering::SeqCst), 4);
}

#[tokio::test]
async fn no_retry_on_4xx_and_overflow_classification() {
    // The measured llama.cpp answer (0006 L8) is a default pattern.
    let body = r#"{"error":{"code":400,"message":"request (40000 tokens) exceeds the available context size (32768 tokens), try increasing it","type":"exceed_context_size_error","n_prompt_tokens":40000,"n_ctx":32768}}"#;
    let fake = serve(vec![Reply::Status(400, body.into())]).await;
    let err = client(&fake.url)
        .call(&msgs(), &LOCATE_ACTIONS, &schema_opts(), &CancellationToken::new())
        .await
        .unwrap_err();
    assert!(matches!(
        err,
        ModelError::Overflow {
            window: Some(32768),
            ..
        }
    ));
    assert_eq!(fake.hits.load(Ordering::SeqCst), 1);

    // Without measured patterns the same text is only suspected.
    let mut config = ClientConfig::new(&fake.url);
    config.overflow_patterns = Vec::new();
    let err = Client::new(config)
        .unwrap()
        .call(&msgs(), &LOCATE_ACTIONS, &schema_opts(), &CancellationToken::new())
        .await
        .unwrap_err();
    assert!(matches!(err, ModelError::SuspectedOverflow { status: 400, .. }));
    assert_eq!(fake.hits.load(Ordering::SeqCst), 2);

    let fake = serve(vec![Reply::Status(404, "not found".into())]).await;
    let err = client(&fake.url)
        .call(&msgs(), &LOCATE_ACTIONS, &schema_opts(), &CancellationToken::new())
        .await
        .unwrap_err();
    assert!(matches!(err, ModelError::Http { status: 404, .. }));
    assert_eq!(fake.hits.load(Ordering::SeqCst), 1);
}

#[tokio::test]
async fn in_stream_overflow_error_frame_is_overflow() {
    let body = r#"{"error":{"code":400,"message":"request (40000 tokens) exceeds the available context size (32768 tokens), try increasing it","type":"exceed_context_size_error","n_prompt_tokens":40000,"n_ctx":32768}}"#;
    let fake = serve(vec![Reply::Sse(vec![(Duration::ZERO, data(body))])]).await;
    let err = client(&fake.url)
        .call(&msgs(), &LOCATE_ACTIONS, &schema_opts(), &CancellationToken::new())
        .await
        .unwrap_err();
    assert!(
        matches!(err, ModelError::Overflow { window: Some(32768), .. }),
        "{err:?}"
    );
    assert_eq!(fake.hits.load(Ordering::SeqCst), 1);
}

#[tokio::test]
async fn connection_refused_is_retried_as_network_error() {
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let url = format!("http://{}", listener.local_addr().unwrap());
    drop(listener);
    let err = client(&url)
        .call(&msgs(), &LOCATE_ACTIONS, &schema_opts(), &CancellationToken::new())
        .await
        .unwrap_err();
    assert!(matches!(err, ModelError::Network(_)), "{err:?}");
}

fn stalling() -> Reply {
    Reply::Sse(vec![
        (Duration::ZERO, content("{\"action\":")),
        (Duration::from_secs(5), content("\"done\"}")),
    ])
}

#[tokio::test]
async fn stall_timeout_is_retried() {
    let fake = serve(vec![stalling(), ok_stream(r#"{"action":"note","text":"x"}"#)]).await;
    let mut config = ClientConfig::new(&fake.url);
    config.timeouts.stall = Duration::from_millis(150);
    config.retry.delays = vec![Duration::from_millis(10)];
    let reply = Client::new(config)
        .unwrap()
        .call(&msgs(), &LOCATE_ACTIONS, &schema_opts(), &CancellationToken::new())
        .await
        .unwrap();
    assert_eq!(reply.usage.attempts, 2);

    let fake = serve(vec![stalling()]).await;
    let mut config = ClientConfig::new(&fake.url);
    config.timeouts.stall = Duration::from_millis(150);
    config.retry.delays = Vec::new();
    let started = Instant::now();
    let err = Client::new(config)
        .unwrap()
        .call(&msgs(), &LOCATE_ACTIONS, &schema_opts(), &CancellationToken::new())
        .await
        .unwrap_err();
    assert!(matches!(err, ModelError::Timeout(TimeoutKind::Stall)));
    assert!(started.elapsed() < Duration::from_secs(2));
}

#[tokio::test]
async fn first_token_timeout_is_not_retried() {
    let fake = serve(vec![Reply::Sse(vec![
        (Duration::ZERO, data(r#"{"choices":[{"index":0,"delta":{"role":"assistant"}}]}"#)),
        (Duration::from_secs(5), content("{}")),
    ])])
    .await;
    let mut config = ClientConfig::new(&fake.url);
    config.timeouts.first_token = Duration::from_millis(200);
    let err = Client::new(config)
        .unwrap()
        .call(&msgs(), &LOCATE_ACTIONS, &schema_opts(), &CancellationToken::new())
        .await
        .unwrap_err();
    assert!(matches!(err, ModelError::Timeout(TimeoutKind::FirstToken)));
    assert_eq!(fake.hits.load(Ordering::SeqCst), 1);
}

#[tokio::test]
async fn cancellation_drops_the_connection() {
    let fake = serve(vec![Reply::Endless(content("{"))]).await;
    let cancel = CancellationToken::new();
    let trigger = cancel.clone();
    tokio::spawn(async move {
        tokio::time::sleep(Duration::from_millis(100)).await;
        trigger.cancel();
    });
    let started = Instant::now();
    let err = client(&fake.url)
        .call(&msgs(), &LOCATE_ACTIONS, &schema_opts(), &cancel)
        .await
        .unwrap_err();
    assert!(matches!(err, ModelError::Cancelled));
    assert!(started.elapsed() < Duration::from_secs(2));
    for _ in 0..100 {
        if fake.hung_up.load(Ordering::SeqCst) {
            return;
        }
        tokio::time::sleep(Duration::from_millis(20)).await;
    }
    panic!("server never saw the client hang up");
}

#[tokio::test]
async fn truncated_unparseable_and_invalid_replies_keep_usage() {
    let fake = serve(vec![Reply::Sse(vec![
        (Duration::ZERO, content("{\"action\":\"wri")),
        (Duration::ZERO, finish("length")),
        (Duration::ZERO, data("[DONE]")),
    ])])
    .await;
    let err = client(&fake.url)
        .call(&msgs(), &EXECUTE_ACTIONS, &schema_opts(), &CancellationToken::new())
        .await
        .unwrap_err();
    let ModelError::ResponseTruncated { raw, usage } = &err else {
        panic!("{err:?}");
    };
    assert_eq!(raw, "{\"action\":\"wri");
    assert_eq!(usage.reported_input_tokens, Some(20)); // prompt_n + cache_n
    assert_eq!(usage.finish_reason.as_deref(), Some("length"));

    let fake = serve(vec![ok_stream("I will read the file.")]).await;
    let err = client(&fake.url)
        .call(&msgs(), &EXECUTE_ACTIONS, &schema_opts(), &CancellationToken::new())
        .await
        .unwrap_err();
    assert!(matches!(&err, ModelError::Unparseable { raw, .. } if raw == "I will read the file."));
    assert!(err.usage().is_some());

    let fake = serve(vec![ok_stream(r#"{"action":"edit","path":"a"}"#)]).await;
    let err = client(&fake.url)
        .call(&msgs(), &EXECUTE_ACTIONS, &schema_opts(), &CancellationToken::new())
        .await
        .unwrap_err();
    let ModelError::InvalidAction { errors, .. } = &err else {
        panic!("{err:?}");
    };
    assert_eq!(errors.len(), 2);
}

#[tokio::test]
async fn eof_without_done_is_accepted_after_finish_reason_only() {
    let fake = serve(vec![Reply::Sse(vec![
        (Duration::ZERO, content(r#"{"action":"step_done"}"#)),
        (Duration::ZERO, finish("stop")),
    ])])
    .await;
    let reply = client(&fake.url)
        .call(&msgs(), &EXECUTE_ACTIONS, &schema_opts(), &CancellationToken::new())
        .await
        .unwrap();
    assert_eq!(reply.action.action, "step_done");
    assert!(reply.usage.server_reported);

    let fake = serve(vec![Reply::Sse(vec![(Duration::ZERO, content("{"))])]).await;
    let mut config = ClientConfig::new(&fake.url);
    config.retry.delays = Vec::new();
    let err = Client::new(config)
        .unwrap()
        .call(&msgs(), &EXECUTE_ACTIONS, &schema_opts(), &CancellationToken::new())
        .await
        .unwrap_err();
    assert!(matches!(err, ModelError::Network(_)));
}

#[tokio::test]
async fn stream_error_frame_and_wrong_content_type() {
    let fake = serve(vec![Reply::Sse(vec![(
        Duration::ZERO,
        data(r#"{"error":{"code":400,"message":"context too long"}}"#),
    )])])
    .await;
    let err = client(&fake.url)
        .call(&msgs(), &EXECUTE_ACTIONS, &schema_opts(), &CancellationToken::new())
        .await
        .unwrap_err();
    // Classified like an HTTP answer: a 400 with overflow keywords is suspected overflow.
    assert!(matches!(err, ModelError::SuspectedOverflow { status: 400, .. }), "{err:?}");
    assert_eq!(fake.hits.load(Ordering::SeqCst), 1);

    let fake = serve(vec![Reply::Json(json!({"choices": []}))]).await;
    let err = client(&fake.url)
        .call(&msgs(), &EXECUTE_ACTIONS, &schema_opts(), &CancellationToken::new())
        .await
        .unwrap_err();
    assert!(matches!(err, ModelError::Protocol(_)));
}

#[tokio::test]
async fn probes_props_and_counts_rendered_prompt() {
    let fake = serve(vec![
        Reply::Json(json!({
            "default_generation_settings": {"n_ctx": 32768},
            "total_slots": 1,
            "model_path": "m.gguf"
        })),
        Reply::Json(json!({"prompt": "<|im_start|>user\nu<|im_end|>\n"})),
        Reply::Json(json!({"tokens": [1, 2, 3, 4, 5]})),
    ])
    .await;
    let client = client(&fake.url);
    let cancel = CancellationToken::new();
    let props = client.props(&cancel).await.unwrap();
    assert_eq!(props.n_ctx, 32768);
    assert_eq!(props.fingerprint, "m.gguf|32768");
    let n = client
        .count_rendered_with(&msgs(), Some(false), &cancel)
        .await
        .unwrap();
    assert_eq!(n, 5);
    let bodies = fake.bodies.lock().await;
    assert_eq!(bodies[1].0, "/apply-template");
    assert_eq!(bodies[1].1["messages"][1]["content"], "u");
    assert_eq!(bodies[1].1["chat_template_kwargs"]["enable_thinking"], false);
    assert_eq!(bodies[2].0, "/tokenize");
    assert_eq!(bodies[2].1["content"], "<|im_start|>user\nu<|im_end|>\n");
    assert_eq!(bodies[2].1["parse_special"], true);
}

#[test]
fn schema_wrappers_and_base_url() {
    let schema = json!({"type": "object"});
    assert_eq!(
        SchemaWrapper::JsonSchema.response_format("x", schema.clone()),
        json!({"type": "json_schema", "schema": {"type": "object"}})
    );
    assert_eq!(
        SchemaWrapper::JsonObject.response_format("x", schema.clone())["type"],
        "json_object"
    );
    assert_eq!(
        SchemaWrapper::OpenAi { strict: false }.response_format("x", schema)["json_schema"]["strict"],
        false
    );
    assert_eq!(server_root("http://h:1/v1/"), "http://h:1");
    assert_eq!(server_root("http://h:1"), "http://h:1");
}

#[tokio::test]
async fn one_request_in_flight() {
    let slow = Reply::Sse(vec![
        (Duration::from_millis(150), content(r#"{"action":"step_done"}"#)),
        (Duration::ZERO, finish("stop")),
        (Duration::ZERO, data("[DONE]")),
    ]);
    let fake = serve(vec![slow]).await;
    let client = Arc::new(client(&fake.url));
    let started = Instant::now();
    let calls = (0..2).map(|_| {
        let client = client.clone();
        tokio::spawn(async move {
            client
                .call(&msgs(), &EXECUTE_ACTIONS, &schema_opts(), &CancellationToken::new())
                .await
                .unwrap()
        })
    });
    for call in calls.collect::<Vec<_>>() {
        call.await.unwrap();
    }
    assert!(started.elapsed() >= Duration::from_millis(300));
}

/// Live smoke test: `cargo test -p cl-model -- --ignored live_llama_cpp --nocapture`.
#[tokio::test]
#[ignore = "needs llama-server at 127.0.0.1:8080"]
async fn live_llama_cpp() {
    let client = Client::new(ClientConfig::new("http://127.0.0.1:8080")).unwrap();
    let cancel = CancellationToken::new();
    let props = client.props(&cancel).await.unwrap();
    println!("props: {props:?}");
    let messages = vec![
        Message::system(format!(
            "You locate code for a task. Reply with exactly one action as JSON.\nActions:\n{}",
            LOCATE_ACTIONS.describe()
        )),
        Message::user(
            "Task: find where the HTTP retry delay is configured in this Rust repository. \
             Start by searching.",
        ),
    ];
    let counted = client
        .count_rendered_with(&messages, Some(false), &cancel)
        .await
        .unwrap();
    println!("count_rendered: {counted}");
    let mut opts = CallOptions::new(512, OutputMode::Schema);
    opts.thinking = Some(false);
    opts.estimated_input_tokens = Some(counted);
    opts.estimated_exact = true;
    opts.id_slot = Some(3);
    let reply = client
        .call(&messages, &LOCATE_ACTIONS, &opts, &cancel)
        .await
        .unwrap();
    println!("text: {}", reply.text);
    println!("action: {}", reply.action.to_value());
    println!("usage: {}", serde_json::to_string(&reply.usage).unwrap());
    assert!(["search", "read", "note", "done"].contains(&reply.action.action.as_str()));
    // The real execute schema in both modes (maxLength, integer bounds, verify pattern)
    // is accepted and constrains the reply.
    let messages = vec![
        Message::system(format!(
            "You change code. Reply with exactly one action as JSON.\nActions:\n{}",
            EXECUTE_ACTIONS.describe()
        )),
        Message::user(
            "In src/a.rs replace `let x = 1;` by `let x = 2;`, verify with the build, and add a note.",
        ),
    ];
    for mode in [SchemaMode::Flat, SchemaMode::OneOf] {
        let mut opts = CallOptions::new(512, OutputMode::Schema);
        opts.thinking = Some(false);
        opts.id_slot = Some(3);
        opts.schema_mode = Some(mode);
        let reply = client
            .call(&messages, &EXECUTE_ACTIONS, &opts, &cancel)
            .await
            .unwrap();
        println!("{mode:?}: {}", reply.action.to_value());
    }
}
