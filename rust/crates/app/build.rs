fn main() {
    let config = slint_build::CompilerConfiguration::new().with_style("fluent".into());
    slint_build::compile_with_config("ui/app.slint", config).expect("the screens compile");
    println!("cargo::rerun-if-env-changed=MESHCORE_RES");
    if std::env::var("CARGO_CFG_TARGET_OS").as_deref() != Ok("windows") {
        return;
    }
    // The icon and the details Windows shows for the file. A cross build without a resource compiler brings them ready-made.
    if let Ok(res) = std::env::var("MESHCORE_RES") {
        println!("cargo::rerun-if-changed={res}");
        println!("cargo::rustc-link-arg-bins={res}");
        return;
    }
    println!("cargo::rerun-if-changed=ui/AppIcon.ico");
    let mut r = winresource::WindowsResource::new();
    r.set_icon("ui/AppIcon.ico").set("ProductName", "MeshCore-X").set("FileDescription", "MeshCore-X (Rust)").set("LegalCopyright", "GNU GPL 3.0");
    r.compile().expect("the icon can be added; this needs the Windows SDK, or windres");
}
