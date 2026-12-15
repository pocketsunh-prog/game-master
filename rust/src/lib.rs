//! Game Master (Rust): a Cheat-Engine-style Windows memory scanner with
//! DeepSeek-powered AI scan planning.

pub mod ai;
pub mod cli;
pub mod config;
pub mod planner;
pub mod process;
pub mod saves;
pub mod scanner;
pub mod session;
pub mod win32;

#[cfg(feature = "gui")]
pub mod gui;

pub const VERSION: &str = env!("CARGO_PKG_VERSION");
