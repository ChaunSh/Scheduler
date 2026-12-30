use std::fs;
use std::path::Path;

use lopdf::Document;
use sync_engine::sha256_hex;
use uuid::Uuid;

use crate::audit_log::{AiFileRole, AiMailError};
use crate::llm_client::MultimodalAttachment;
use crate::llm_presets::{LlmProviderConfig, PdfRouteStrategy};

pub struct PreparedCalendarPdf {
    pub route: PdfRouteStrategy,
    pub page_count: usize,
    pub page_texts: Vec<String>,
    pub prompt_text: String,
    pub attachments: Vec<MultimodalAttachment>,
}

/// Abstract PDF page-to-PNG rasterizer (production uses WinRT `Windows.Data.Pdf`).
pub trait PdfRasterizer: Send + Sync {
    fn rasterize_pages_to_png(
        &self,
        pdf_bytes: &[u8],
        target_width_px: u32,
    ) -> Result<Vec<Vec<u8>>, AiMailError>;
}

/// Production Windows PDF rasterizer powered by `Windows.Data.Pdf.PdfDocument`.
#[derive(Debug, Default, Clone, Copy)]
pub struct WinRtPdfRasterizer;

impl PdfRasterizer for WinRtPdfRasterizer {
    fn rasterize_pages_to_png(
        &self,
        pdf_bytes: &[u8],
        target_width_px: u32,
    ) -> Result<Vec<Vec<u8>>, AiMailError> {
        let bytes = pdf_bytes.to_vec();
        let width = target_width_px.max(600);
        std::thread::spawn(move || render_pdf_winrt_sync(&bytes, width))
            .join()
            .map_err(|_| AiMailError::Pdf("WinRT PDF rasterizer thread panicked".into()))?
    }
}

fn render_pdf_winrt_sync(pdf_bytes: &[u8], target_width_px: u32) -> Result<Vec<Vec<u8>>, AiMailError> {
    use windows::Data::Pdf::{PdfDocument, PdfPageRenderOptions};
    use windows::Graphics::Imaging::BitmapEncoder;
    use windows::Storage::Streams::{DataReader, DataWriter, InMemoryRandomAccessStream};
    use windows::Win32::System::WinRT::{RoInitialize, RO_INIT_MULTITHREADED};

    let _ = unsafe { RoInitialize(RO_INIT_MULTITHREADED) };

    let input_stream = InMemoryRandomAccessStream::new()
        .map_err(|e| AiMailError::Pdf(format!("create input stream: {e}")))?;
    let writer = DataWriter::CreateDataWriter(&input_stream)
        .map_err(|e| AiMailError::Pdf(format!("create data writer: {e}")))?;
    writer
        .WriteBytes(pdf_bytes)
        .map_err(|e| AiMailError::Pdf(format!("write pdf bytes: {e}")))?;
    writer
        .StoreAsync()
        .map_err(|e| AiMailError::Pdf(format!("store pdf start: {e}")))?
        .join()
        .map_err(|e| AiMailError::Pdf(format!("store pdf await: {e}")))?;
    writer
        .FlushAsync()
        .map_err(|e| AiMailError::Pdf(format!("flush pdf start: {e}")))?
        .join()
        .map_err(|e| AiMailError::Pdf(format!("flush pdf await: {e}")))?;
    input_stream
        .Seek(0)
        .map_err(|e| AiMailError::Pdf(format!("seek input stream: {e}")))?;

    let doc = PdfDocument::LoadFromStreamAsync(&input_stream)
        .map_err(|e| AiMailError::Pdf(format!("PdfDocument::LoadFromStreamAsync start: {e}")))?
        .join()
        .map_err(|e| AiMailError::Pdf(format!("PdfDocument::LoadFromStreamAsync await: {e}")))?;
    let page_count = doc
        .PageCount()
        .map_err(|e| AiMailError::Pdf(format!("PageCount: {e}")))?;
    let png_encoder_id = BitmapEncoder::PngEncoderId()
        .map_err(|e| AiMailError::Pdf(format!("PngEncoderId: {e}")))?;

    let mut pages_png = Vec::with_capacity(page_count as usize);
    for idx in 0..page_count {
        let page = doc
            .GetPage(idx)
            .map_err(|e| AiMailError::Pdf(format!("GetPage({idx}): {e}")))?;
        let out_stream = InMemoryRandomAccessStream::new()
            .map_err(|e| AiMailError::Pdf(format!("create out stream: {e}")))?;
        let options = PdfPageRenderOptions::new()
            .map_err(|e| AiMailError::Pdf(format!("PdfPageRenderOptions::new: {e}")))?;
        options
            .SetDestinationWidth(target_width_px)
            .map_err(|e| AiMailError::Pdf(format!("SetDestinationWidth: {e}")))?;
        options
            .SetBitmapEncoderId(png_encoder_id)
            .map_err(|e| AiMailError::Pdf(format!("SetBitmapEncoderId: {e}")))?;

        page.RenderWithOptionsToStreamAsync(&out_stream, &options)
            .map_err(|e| AiMailError::Pdf(format!("RenderWithOptionsToStreamAsync start: {e}")))?
            .join()
            .map_err(|e| AiMailError::Pdf(format!("RenderWithOptionsToStreamAsync await: {e}")))?;

        let size = out_stream
            .Size()
            .map_err(|e| AiMailError::Pdf(format!("out_stream.Size: {e}")))?;
        out_stream
            .Seek(0)
            .map_err(|e| AiMailError::Pdf(format!("out_stream.Seek: {e}")))?;
        let reader = DataReader::CreateDataReader(&out_stream)
            .map_err(|e| AiMailError::Pdf(format!("CreateDataReader: {e}")))?;
        reader
            .LoadAsync(size as u32)
            .map_err(|e| AiMailError::Pdf(format!("DataReader::LoadAsync start: {e}")))?
            .join()
            .map_err(|e| AiMailError::Pdf(format!("DataReader::LoadAsync await: {e}")))?;
        let mut png_bytes = vec![0u8; size as usize];
        reader
            .ReadBytes(&mut png_bytes)
            .map_err(|e| AiMailError::Pdf(format!("DataReader::ReadBytes: {e}")))?;
        pages_png.push(png_bytes);
    }

    Ok(pages_png)
}

pub fn extract_pdf_page_texts(pdf_bytes: &[u8]) -> Result<Vec<String>, AiMailError> {
    let doc = Document::load_mem(pdf_bytes)
        .map_err(|e| AiMailError::Pdf(format!("lopdf load_mem failed: {e}")))?;
    let pages = doc.get_pages();
    let mut texts = Vec::with_capacity(pages.len());
    for page_num in pages.keys() {
        let txt = doc.extract_text(&[*page_num]).unwrap_or_default();
        texts.push(txt.trim().to_string());
    }
    Ok(texts)
}

/// Dual-path academic calendar PDF preprocessor:
/// - `NativePdf` (Gemini): caches original PDF and sends `application/pdf` directly.
/// - `RasterizePagesWithTextLayer` (MiniMax, Kimi, DeepSeek `deepseek-flash`, Custom):
///   renders each page to PNG and includes extracted per-page text layer.
pub fn prepare_calendar_pdf(
    pdf_name: &str,
    pdf_bytes: &[u8],
    config: &LlmProviderConfig,
    rasterizer: &dyn PdfRasterizer,
    cache_dir: &Path,
) -> Result<PreparedCalendarPdf, AiMailError> {
    let route = config.route_pdf()?;
    fs::create_dir_all(cache_dir)?;

    let page_texts = extract_pdf_page_texts(pdf_bytes).unwrap_or_default();
    let mut attachments = Vec::new();
    let mut prompt_text = format!(
        "Analyze academic calendar PDF '{pdf_name}' and extract holidays, holiday class cancellations (HOLIDAY_CANCEL), and day substitutions (DAY_SUBSTITUTION). Include exact 1-based page_number and verbatim evidence_quote for each rule.\n"
    );

    match route {
        PdfRouteStrategy::NativePdf => {
            let sha = sha256_hex(pdf_bytes);
            let path = cache_dir.join(format!("{}_{}.pdf", Uuid::now_v7().simple(), &sha[..8]));
            fs::write(&path, pdf_bytes)?;
            attachments.push(MultimodalAttachment {
                role: AiFileRole::CalendarNativePdf,
                original_name: pdf_name.to_string(),
                mime_type: "application/pdf".into(),
                bytes: pdf_bytes.to_vec(),
                local_cache_path: path,
                sha256_hex: sha,
            });
            if !page_texts.is_empty() {
                prompt_text.push_str(&format!("\nDetected {} pages.\n", page_texts.len()));
            }
            Ok(PreparedCalendarPdf {
                route,
                page_count: page_texts.len().max(1),
                page_texts,
                prompt_text,
                attachments,
            })
        }
        PdfRouteStrategy::RasterizePagesWithTextLayer => {
            let png_pages = rasterizer.rasterize_pages_to_png(pdf_bytes, 1400)?;
            let page_count = png_pages.len();
            for (idx, png_bytes) in png_pages.into_iter().enumerate() {
                let page_no = idx + 1;
                let sha = sha256_hex(&png_bytes);
                let path = cache_dir.join(format!(
                    "{}_p{page_no}_{}.png",
                    Uuid::now_v7().simple(),
                    &sha[..8]
                ));
                fs::write(&path, &png_bytes)?;
                attachments.push(MultimodalAttachment {
                    role: AiFileRole::CalendarPagePng,
                    original_name: format!("{pdf_name}_page_{page_no}.png"),
                    mime_type: "image/png".into(),
                    bytes: png_bytes,
                    local_cache_path: path,
                    sha256_hex: sha,
                });

                if let Some(txt) = page_texts.get(idx) {
                    if !txt.is_empty() {
                        prompt_text.push_str(&format!("\n--- Page {page_no} Text Layer ---\n{txt}\n"));
                    }
                }
            }
            Ok(PreparedCalendarPdf {
                route,
                page_count,
                page_texts,
                prompt_text,
                attachments,
            })
        }
    }
}
