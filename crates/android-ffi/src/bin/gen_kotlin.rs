use std::path::PathBuf;

fn main() {
    let manifest_dir = PathBuf::from(env!("CARGO_MANIFEST_DIR"));
    let workspace_root = manifest_dir
        .parent()
        .and_then(|p| p.parent())
        .expect("workspace root");

    let lib_path = workspace_root.join("target").join("debug").join("android_ffi.dll");
    let out_dir = workspace_root
        .join("apps")
        .join("android")
        .join("app")
        .join("src")
        .join("main")
        .join("java");

    let lib_str = lib_path.to_str().expect("utf8 lib path").to_string();
    let out_str = out_dir.to_str().expect("utf8 out path").to_string();

    uniffi::generate(uniffi::GenerateOptions {
        languages: vec![uniffi::TargetLanguage::Kotlin],
        source: lib_str.into(),
        out_dir: out_str.into(),
        crate_filter: Some("android_ffi".to_string()),
        ..Default::default()
    })
    .expect("UniFFI Kotlin binding generation failed");

    println!("Generated UniFFI Kotlin bindings in {}", out_dir.display());
}
